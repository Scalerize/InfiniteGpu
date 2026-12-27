using System.Diagnostics;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class ProviderProcess
{
    internal static void VerifyComputeInstallation()
    {
        ComputeLeaseProbe.NegativeControls();
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        if (File.Exists(Path.Combine(directory.FullName, "InfiniteGPU.Inference.Worker.exe")))
            throw new InvalidDataException("Build the test project with ComputeOnlyTest to isolate the ONNX runtimes.");
        if (Directory.Exists(Path.Combine(directory.FullName, "Capture")) ||
            directory.EnumerateFiles().Any(Interpreter))
            throw new InvalidDataException("Use a dedicated build without the sender's capture package.");
        foreach (var role in new[] { "Inference", "Training" })
        {
            var images = new DirectoryInfo(Path.Combine(directory.FullName, role));
            if (!images.Exists || images.EnumerateFiles("*", SearchOption.AllDirectories).Any(Interpreter))
                throw new InvalidDataException("Missing native worker or unexpected capture dependency.");
        }

        static bool Interpreter(FileInfo file) => file.Name.StartsWith("python", StringComparison.OrdinalIgnoreCase) ||
            file.Extension.ToLowerInvariant() is ".py" or ".pyw" or ".pyc" or ".pyd" or ".whl" ||
            file.Name is "runtime.zip" or "runtime.index";
    }

    // Child processes are independent of this machine's converter toolchain.
    private static void ConfigureNativeProcess(ProcessStartInfo info)
    {
        foreach (string key in info.Environment.Keys.Where(k =>
            k.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase) ||
            k.StartsWith("CONDA", StringComparison.OrdinalIgnoreCase) ||
            k.StartsWith("VIRTUAL_ENV", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        if (OperatingSystem.IsWindows()) info.Environment["PATH"] = Environment.SystemDirectory;
    }
}
