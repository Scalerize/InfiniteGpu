using System.Runtime.InteropServices;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Isolation;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.Inference.Worker;

/// <summary>One ABI binding per verified worker. Never load a provider selected by model data.</summary>
internal static class RuntimeBinding
{
    internal static void Initialize(bool extendedCpu)
    {
        if (extendedCpu)
        {
            // The supported ORT resolver hook must be set before the first native call.
            using var image = CpuRuntimeImage.OpenVerified(AppContext.BaseDirectory);
            OrtEnv.DisableDllImportResolver = true;
            var library = NativeLibrary.Load(image.Name);
            NativeLibrary.SetDllImportResolver(typeof(OrtEnv).Assembly, (name, _, _) =>
                name == "onnxruntime" ? library : IntPtr.Zero);
        }

        var environment = OrtEnv.Instance();
        environment.DisableTelemetryEvents();
        string version = extendedCpu ? KernelRuntimeDto.CpuVersion : KernelRuntimeDto.DesktopVersion;
        if (environment.GetVersionString() != version) throw new InvalidDataException("Mismatched ONNX runtime.");
    }
}
