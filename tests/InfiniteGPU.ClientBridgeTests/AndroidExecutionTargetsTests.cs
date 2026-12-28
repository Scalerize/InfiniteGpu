using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Mobile.Bridge;
using InfiniteGPU.Runtime;
using System.Runtime.CompilerServices;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

internal static class AndroidExecutionTargetsTests
{
    private const string Directory = "/data/app/~~example==/example.app-xyz_12==/lib/arm64";
    private const string Module = "/libig_region_kernel.so";
    private static readonly ExecutionTarget Gpu = new(Processor.Gpu, "LiteRT");
    private static readonly ExecutionTarget Npu = new(Processor.Npu, "LiteRT");
    private static readonly ExecutionTarget Vulkan = new(Processor.Gpu, "Vulkan");

    internal static void Run()
    {
        var host = AndroidExecutionTargets.FromInstaller(Directory, true, 37);
        var isolated = AndroidExecutionTargets.FromKernelImage(Directory + Module);
        var adopted = AndroidExecutionTargets.FromKernelImage(
            "/mnt/expand/2850de19-1b1b-4732-bcba-a34fbcfaf326/app/test-app/lib/arm64" + Module);
        Check(Targets(adopted).SequenceEqual([Gpu, Npu]));
        Check(Targets(AndroidExecutionTargets.FromInstaller(Directory, false, 37)).Length == 0);
        Check(Targets(AndroidExecutionTargets.FromInstaller(Directory, true, 28)).Length == 0);
        Check(Targets(AndroidExecutionTargets.FromInstaller(Directory, true, 29)).SequenceEqual([Gpu]));
        Check(Targets(AndroidExecutionTargets.FromInstaller(Directory, true, 30)).SequenceEqual([Gpu]));
        Check(Targets(AndroidExecutionTargets.FromInstaller(Directory, true, 31)).SequenceEqual([Gpu, Npu]));

        foreach (string? path in new[] { null, "", "lib/arm64", "/data/user/0/example/files/lib/arm64",
            "/data/local/tmp/lib/arm64", "/data/app/demo/base.apk!/lib/arm64-v8a",
            "/data/app/demo/split_config.arm64_v8a.apk!/lib/arm64", "/data/app/demo/base.apk/lib/arm64",
            "/data/app/demo/../lib/arm64", "/data/app/demo/./lib/arm64", "/data/app/demo//lib/arm64",
            "/data/app/demo/lib/x86_64", "/mnt/expand/other/app/example/lib/arm64",
            "/data/app/demo:other/lib/arm64", "/data/app/demo%2fother/lib/arm64",
            "/data/app/demo\\other/lib/arm64", "/data/app/" + new string('x', 4096) + "/lib/arm64" })
        {
            Check(Targets(AndroidExecutionTargets.FromInstaller(path, true, 37)).Length == 0);
            Check(Targets(AndroidExecutionTargets.FromKernelImage(path + Module)).Length == 0);
        }
        Check(Targets(AndroidExecutionTargets.FromKernelImage(Directory + "/libLiteRt.so")).Length == 0);
        Check(Targets(AndroidExecutionTargets.FromKernelImage(Directory + Module + ".old")).Length == 0);

        foreach (var devices in new[] { host, isolated })
        {
            Check(Targets(devices).SequenceEqual([Gpu, Npu]));
            Check(devices.Create(() => true, [Gpu]).Single().Target == Gpu);
            Check(devices.Create(() => true, [Npu]).Single().Target == Npu);
            Check(!devices.Create(() => true, [new(Processor.Npu, "LiteRT", 1)]).Any());
            Check(!devices.Create(() => true, [], "renderer").Any());
            Check(!devices.Create(() => false, [Gpu, Npu, Vulkan], "renderer").Any());
            bool permitted = true;
            using var iterator = devices.Create(() => permitted, [Gpu, Npu]).GetEnumerator();
            Check(iterator.MoveNext() && iterator.Current.Target == Gpu);
            permitted = false;
            Check(!iterator.MoveNext());
        }

        // The resolver only chooses the candidate. Existing numerical and cost checks still apply.
        var convolution = new TensorRegion([new(ScalarType.Float32, [1, 1, 3, 3]),
            new(ScalarType.Float32, [1, 1, 2, 2])], [new(new Convolution(2, 1, false, [], [], []), [0, 1])], [2], 4096);
        var matrix = new TensorRegion([new(ScalarType.Float32, [2, 2])],
            [new(new TensorOperation(OperationKind.MatMul), [0, 0])], [1], 4096);
        var elementwise = new TensorRegion([new(ScalarType.Float32, [2, 2])],
            [new(new TensorOperation(OperationKind.Add), [0, 0])], [1], 4096);
        static TensorRegion Product(int width) => new([new(ScalarType.Float32, [1, width]),
            new(ScalarType.Float32, [width, 1])], [new(new TensorOperation(OperationKind.MatMul), [0, 1])], [2], 8192);
        static TensorRegion Identity(ScalarType type, int rank) => new(
            [new(type, Enumerable.Repeat(1L, rank).ToArray())],
            [new(new TensorOperation(OperationKind.Identity), [0])], [1], 4096);
        var integerInput = new TensorRegion([new(ScalarType.Int32, [2, 2])],
            [new(new TensorConversion(ScalarType.Float32), [0])], [1], 4096);
        foreach (var devices in new[] { host, isolated, default(AndroidExecutionTargets) })
        {
            Check(!devices.Create(() => true, [Vulkan], null, convolution).Any());
            Check(devices.Create(() => true, [Vulkan], "renderer", convolution).Single() is PhoneConvolution);
            Check(devices.Create(() => true, [Vulkan], "renderer", matrix).Single() is VulkanMatrixBackend);
            Check(devices.Create(() => true, [Vulkan], "renderer").Single() is VulkanMatrixBackend);
            Check(devices.Create(() => true, [Vulkan], "renderer", Product(512)).Single() is VulkanMatrixBackend);
            Check(!devices.Create(() => true, [Vulkan], "renderer", Product(513)).Any());
            Check(!devices.Create(() => true, [Vulkan], "renderer", elementwise).Any());
        }
        foreach (var devices in new[] { host, isolated })
        {
            ExecutionTarget[] grants = [Vulkan, Gpu, Npu];
            var alternatives = devices.Create(() => true, grants, "renderer", elementwise).Select(x => x.Target);
            Check(alternatives.SequenceEqual([Gpu, Npu]));
            Check(devices.Create(() => true, grants, "renderer", matrix).Select(x => x.Target).SequenceEqual(grants));
            foreach (var type in new[] { ScalarType.Float32, ScalarType.Bool })
            {
                var accepted = devices.Create(() => true, grants, "renderer", Identity(type, 4));
                Check(accepted.Select(x => x.Target).SequenceEqual([Gpu, Npu]));
                Check(!devices.Create(() => true, grants, "renderer", Identity(type, 5)).Any());
            }
            Check(!devices.Create(() => true, grants, "renderer", integerInput).Any());
        }
        Console.WriteLine("PASS Android installed and isolated LiteRT candidates, API levels, extraction and APK " +
            "paths, revocation, exact targets, LiteRT layouts and Vulkan Conv/MatMul resolution. No driver execution.");
    }

    private static ExecutionTarget[] Targets(AndroidExecutionTargets devices) =>
        [.. devices.Create(() => true, [Gpu, Npu]).Select(d => d.Target)];

    private static void Check(bool success, [CallerLineNumber] int line = 0)
    {
        if (!success) throw new InvalidDataException($"Android candidate test failed at line {line}.");
    }
}
