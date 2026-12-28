using InfiniteGPU.Desktop.Services;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime.PyTorch;

if (!OperatingSystem.IsWindows() || args is not ["--pipe"]) return 2;
try
{
    AppContainerToken.RequireCurrent();
    string? image = Environment.GetEnvironmentVariable("INFINITEGPU_CAPTURE_IMAGE");
    string? digest = Environment.GetEnvironmentVariable("INFINITEGPU_MODULE_SHA256");
    if (image == null || !Path.IsPathFullyQualified(image) || digest is not { Length: 64 }) return 2;
    Directory.SetCurrentDirectory(Path.GetTempPath());
    using var requests = Console.OpenStandardOutput();
    using var responses = Console.OpenStandardInput();
    // The host owns the hard deadline, job, process memory limit and cancellation.
    PyTorchSession.RunDesktop(image, Convert.FromHexString(digest),
        new FxPipeExecutor(requests, responses), CancellationToken.None,
        gradients: Environment.GetEnvironmentVariable("INFINITEGPU_FX_GRADIENTS") == "1",
        saveState: Environment.GetEnvironmentVariable("INFINITEGPU_FX_STATE") == "1");
    return 0;
}
catch (NotSupportedException) { return 3; }
catch (InvalidDataException) { return 4; }
catch (Exception) { return 1; } // Never send Python errors, stack frames or model-controlled text to the parent.
