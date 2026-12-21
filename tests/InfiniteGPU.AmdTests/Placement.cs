using System.Text.Json;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.AmdTests;

internal sealed record Placement(bool VerifiedAdapter, int DirectMlEvents, int CpuEvents, int OtherEvents)
{
    internal static SessionOptions Options(AdapterSnapshot adapter)
    {
        var options = new SessionOptions
        {
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            EnableMemoryPattern = false,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        try
        {
            // Every operator in this fixed graph must be placed on DirectML.
            options.AddSessionConfigEntry("session.disable_cpu_ep_fallback", "1");
            options.AppendExecutionProvider_DML(adapter.Index);
            return options;
        }
        catch { options.Dispose(); throw; }
    }

    internal static Placement Trace(AdapterSnapshot adapter, byte[] model, NamedOnnxValue[] inputs)
    {
        var folder = Directory.CreateTempSubdirectory("InfiniteGPU-AmdTrace-");
        try
        {
            using var options = Options(adapter);
            options.ProfileOutputPathPrefix = Path.Combine(folder.FullName, "trace");
            options.EnableProfiling = true;
            using var session = new InferenceSession(model, options);
            using var results = session.Run(inputs);
            bool verified = InferenceDevices.HasGpuPlacement(session, adapter.VendorId) && WindowsAdapter.Read(adapter) != null;
            var file = Path.GetFullPath(session.EndProfiling());
            if (!folder.FullName.Equals(Path.GetDirectoryName(file), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            using var log = JsonDocument.Parse(File.ReadAllBytes(file));
            int gpu = 0, cpu = 0, other = 0;
            foreach (var item in log.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("args", out var args) || !args.TryGetProperty("provider", out var provider)) continue;
                switch (provider.GetString()?.ToLowerInvariant())
                {
                    case "dmlexecutionprovider": gpu++; break;
                    case "cpuexecutionprovider": cpu++; break;
                    default: other++; break;
                }
            }
            return new(verified, gpu, cpu, other);
        }
        finally
        {
            foreach (var file in folder.EnumerateFiles("trace*.json", SearchOption.TopDirectoryOnly)) file.Delete();
            folder.Delete();
        }
    }
}
