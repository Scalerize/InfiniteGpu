#if TEST_DIRECTML
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;

namespace InfiniteGPU.PartitionTests;

internal static class DirectMlProfile
{
    private static readonly Lazy<AdapterSnapshot> Selection = new(() =>
        AcceleratorSelection.SelectGpu(-2) ?? throw new InvalidOperationException("No verified DirectML hardware."));
    internal static AdapterSnapshot Adapter => Selection.Value;

    internal static Dictionary<string, NamedOnnxValue> Run(byte[] model, NamedOnnxValue[] feeds,
        out int gpu, out int cpu, out string placement)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DirectML requires Windows.");
        string prefix = Path.Combine(Path.GetTempPath(), $"infinitegpu-dml-{Guid.NewGuid():N}");
        using var options = new SessionOptions
        {
            EnableMemoryPattern = false,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            ProfileOutputPathPrefix = prefix,
            EnableProfiling = true,
            IntraOpNumThreads = 1, InterOpNumThreads = 1
        };
        Xunit.Assert.NotNull(WindowsAdapter.Read(Adapter));
        options.AppendExecutionProvider_DML(Adapter.Index);
        using var session = new InferenceSession(model, options);
        using var pinned = new PinnedInferenceInputs(feeds);
        using var result = session.Run(pinned.Names, pinned.Values);
        Xunit.Assert.True(InferenceDevices.HasGpuPlacement(session, Adapter.VendorId));
        using var inputs = session.GetMemoryInfosForInputs();
        using var outputs = session.GetMemoryInfosForOutputs();
        var placements = session.GetEpDeviceForInputs().Select(d => d is null ? "none" : $"{d.EpName}({d.HardwareDevice.VendorId:X})");
        placement = $"DXGI {Adapter.Index} {Adapter.Info.Name}, EP {string.Join(',', placements)}, memory {string.Join(',', inputs.Select(i => $"{i.Name}.{i.GetVendorId():X}"))} / {string.Join(',', outputs.Select(i => i.Name))}";
        var file = session.EndProfiling();
        if (!Path.GetFullPath(file).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The profile was created outside the requested temporary path.");
        gpu = 0;
        cpu = 0;
        try
        {
            using var log = JsonDocument.Parse(File.ReadAllBytes(file));
            foreach (var record in log.RootElement.EnumerateArray())
            {
                if (!record.TryGetProperty("args", out var args) || !args.TryGetProperty("provider", out var provider)) continue;
                if (provider.GetString()?.Equals("DmlExecutionProvider", StringComparison.OrdinalIgnoreCase) == true) gpu++;
                if (provider.GetString()?.Equals("CPUExecutionProvider", StringComparison.OrdinalIgnoreCase) == true) cpu++;
            }
        }
        finally { File.Delete(file); }
        return result.ToDictionary(item => item.Name, item =>
        {
            var output = InferenceTensors.Copy(item, 64 << 20);
            return TensorCodec.Decode(item.Name, TensorCodec.Encode(output.Data!, output.Dimensions!, 64 << 20));
        });
    }
}
#endif
