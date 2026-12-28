using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using InfiniteGPU.Compute.Operators;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace InfiniteGPU.Mobile.Diagnostics.Vulkan;

internal sealed class VulkanProbeException(string reason) : Exception(reason);

internal delegate byte[] VulkanInvoke(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right);
internal sealed record VulkanKernel(string Renderer, string Description, VulkanInvoke Invoke);
internal sealed record VulkanProgram<T>(uint[] Code, int LeftBytes, int RightBytes, int OutputBytes,
    uint GroupsX, uint GroupsY, Func<VulkanKernel, T> Consume)
{
    internal int Bytes => checked(LeftBytes + RightBytes + OutputBytes);
}

/// <summary>One isolated compute queue, no CPU delegate, graphics surface or NNAPI device.</summary>
internal static class VulkanProbe
{
    private static int _busy;
    private static readonly string[] SoftwareNames =
    [
        "software", "swiftshader", "llvmpipe", "lavapipe", "softpipe", "warp", "basic render",
        "virtual", "virtio", "vulkan emulator", "emulated", "gfxstream", "goldfish", "ranchu", "virgl", "venus"
    ];

    internal static VulkanResult Run(Convolution op, float[] input, float[] filter) =>
        RunAsync(op, input, filter, 64L << 20, static () => true).GetAwaiter().GetResult();

    internal static Task<VulkanResult> IdentifyAsync(long limit, Func<bool> canRun) =>
        RunAsync(new Convolution(2, 1, false, [], [], []), ConvolutionSample.Input, ConvolutionSample.Filter, limit, canRun);

    internal static async Task<VulkanResult> RunAsync(Convolution op, float[] input, float[] filter,
        long limit, Func<bool> canRun)
    {
        if (limit is < ConvSpirv.WordCount * sizeof(float) or > 64L << 20)
            throw new VulkanProbeException("Allocation GPU non autorisée.");
        if (input.Length != ConvSpirv.InputCount || filter.Length != ConvSpirv.KernelCount ||
            !input.All(float.IsFinite) || !filter.All(float.IsFinite))
            throw new ArgumentException("Expected a finite 3×3 input and a 2×2 kernel.");
        long start = Stopwatch.GetTimestamp();
        var program = new VulkanProgram<VulkanResult>(ConvSpirv.Build(op), input.Length * sizeof(float),
            filter.Length * sizeof(float), ConvSpirv.OutputCount * sizeof(float), 2, 2, kernel =>
            {
                var result = kernel.Invoke(MemoryMarshal.AsBytes(input.AsSpan()), MemoryMarshal.AsBytes(filter.AsSpan()));
                var values = MemoryMarshal.Cast<byte, float>(result).ToArray();
                if (!values.All(float.IsFinite)) throw new VulkanProbeException("Sortie GPU incomplète ou non finie.");
                return new(kernel.Description, values, Stopwatch.GetElapsedTime(start).TotalMilliseconds, kernel.Renderer);
            });
        return await RunProgramAsync(program, limit, canRun).ConfigureAwait(false);
    }

    internal static async Task<T> RunProgramAsync<T>(VulkanProgram<T> program, long limit, Func<bool> canRun)
    {
        if (program.LeftBytes <= 0 || program.RightBytes <= 0 || program.OutputBytes <= 0 || program.Bytes > limit ||
            limit > 64L << 20 || program.GroupsX is 0 or > 64 || program.GroupsY is 0 or > 64)
            throw new VulkanProbeException("Programme GPU hors limites.");
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            throw new VulkanProbeException("Le pilote termine encore le test précédent.");

        // Never unload a driver or release an in-flight allocation from a timeout callback.
        // If a native call stalls, its worker keeps ownership until the queue is safe.
        long started = Stopwatch.GetTimestamp();
        bool Allowed() => Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(15) && canRun();
        // A compiled pipeline waits synchronously for its next invocation. Avoid holding
        // a pool thread needed by callers, particularly on a one-core worker.
        Task<T> work;
        try
        {
            work = Task.Factory.StartNew(() =>
            {
                try { return Execute(program, (ulong)limit, Allowed); }
                finally { Volatile.Write(ref _busy, 0); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default);
        }
        catch
        {
            Volatile.Write(ref _busy, 0);
            throw;
        }
        try { return await work.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            _ = work.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw new VulkanProbeException("Délai du pilote dépassé.");
        }
    }

    private static unsafe T Execute<T>(VulkanProgram<T> program, ulong limit, Func<bool> canRun)
    {
        if (!canRun()) throw new VulkanProbeException("Test GPU suspendu.");
        string loader = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.SystemDirectory, "vulkan-1.dll")
            : OperatingSystem.IsAndroid() || RuntimeInformation.RuntimeIdentifier.StartsWith("linux-bionic-", StringComparison.Ordinal)
                ? "libvulkan.so" : "libvulkan.so.1";
        try
        {
            Check(vkInitialize(loader), "chargement");
            var application = new VkApplicationInfo { apiVersion = VK_API_VERSION_1_0 };
            var create = new VkInstanceCreateInfo { pApplicationInfo = &application };
            Check(vkCreateInstance(&create, out var instance), "instance");
            var vk = new VkInstanceApi(instance);
            try
            {
                var (gpu, family, renderer, description) = SelectDevice(vk);
                float priority = 1;
                var queueInfo = new VkDeviceQueueCreateInfo
                {
                    queueFamilyIndex = family, queueCount = 1, pQueuePriorities = &priority
                };
                var info = new VkDeviceCreateInfo { pQueueCreateInfos = &queueInfo, queueCreateInfoCount = 1 };
                Check(vk.vkCreateDevice(gpu, &info, out var device), "périphérique");
                var api = new VkDeviceApi(vk, device);
                try
                {
                    vk.vkGetPhysicalDeviceMemoryProperties(gpu, out var memory);
                    return VulkanDispatch.Run(api, memory, family, program, limit, canRun, renderer, description);
                }
                finally { api.vkDestroyDevice(); }
            }
            finally { vk.vkDestroyInstance(); }
        }
        finally { vkShutdown(); }
    }

    private static unsafe (VkPhysicalDevice Device, uint Family, string Renderer, string Description) SelectDevice(VkInstanceApi vk)
    {
        uint count = 0;
        Check(vk.vkEnumeratePhysicalDevices(&count, null), "inventaire");
        if (count is 0 or > 64) throw new VulkanProbeException("Aucun GPU identifié.");
        var devices = new VkPhysicalDevice[count];
        fixed (VkPhysicalDevice* p = devices)
            Check(vk.vkEnumeratePhysicalDevices(&count, p), "inventaire");

        for (int i = 0; i < count; i++)
        {
            var gpu = devices[i];
            var properties = vk.vkGetPhysicalDeviceProperties(gpu);
            var bytes = new ReadOnlySpan<byte>(properties.deviceName, 256);
            int length = bytes.IndexOf((byte)0);
            if (length <= 0) continue;
            string name = Encoding.UTF8.GetString(bytes[..length]).Trim();
            if (!IsHardware(properties.deviceType, properties.vendorID, name)) continue;
            uint families = 0;
            vk.vkGetPhysicalDeviceQueueFamilyProperties(gpu, &families, null);
            if (families is 0 or > 256) continue;
            var queues = new VkQueueFamilyProperties[families];
            fixed (VkQueueFamilyProperties* q = queues)
                vk.vkGetPhysicalDeviceQueueFamilyProperties(gpu, &families, q);
            for (uint family = 0; family < families; family++)
            {
                var queue = queues[family];
                if (queue.queueCount > 0 && (queue.queueFlags & VkQueueFlags.Compute) != 0)
                {
                    var v = properties.apiVersion;
                    return (gpu, family, name, $"{name} · Vulkan {v.Major}.{v.Minor}.{v.Patch} · pilote {properties.driverVersion}");
                }
            }
        }
        throw new VulkanProbeException("Aucun GPU matériel avec file de calcul.");
    }

    internal static bool IsHardware(VkPhysicalDeviceType type, uint vendor, string name) =>
        type is VkPhysicalDeviceType.IntegratedGpu or VkPhysicalDeviceType.DiscreteGpu &&
        vendor is not (0 or 0x1414 or 0x1AE0 or 0x10005) &&
        !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl) &&
        !SoftwareNames.Any(text => name.Contains(text, StringComparison.OrdinalIgnoreCase));

    internal static void Check(VkResult result, string stage)
    {
        if (result != VkResult.Success) throw new VulkanProbeException($"{stage} · {result}");
    }
}
