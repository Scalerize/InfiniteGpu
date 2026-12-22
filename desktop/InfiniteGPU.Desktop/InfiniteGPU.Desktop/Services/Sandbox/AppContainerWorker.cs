using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.Desktop.Services;

/// <summary>One disposable, capability-free AppContainer for one native computation session.</summary>
[SupportedOSPlatform("windows")]
internal sealed class AppContainerWorker : IDisposable
{
    private readonly WorkerProfile _profile;
    private readonly WorkerImage _image;
    private readonly SafeFileHandle _job;
    private int _disposed;
    internal Process Process { get; }
    internal Stream Input { get; }
    internal Stream Output { get; }
    internal Stream Error { get; }
    internal string TempDirectory => _profile.Temporary;
    internal string ProfileDirectory => _profile.Folder;
    internal string ImageDirectory => _image.DirectoryPath;
    internal string ProfileName => _profile.Name;

    internal static bool PipelinesAvailable => File.Exists(Package) &&
        File.Exists(Path.Combine(Path.GetDirectoryName(Package)!, "worker.py"));

    private static string Package
    {
        get
        {
            string directory = Path.Combine(AppContext.BaseDirectory, "Pipelines");
            string installed = Path.Combine(directory, "python.exe");
            return File.Exists(installed) && WorkerImage.IsInstalled(installed)
                ? installed : Path.Combine(directory, "InfiniteGPU.Pipelines.zip");
        }
    }

    internal static AppContainerWorker StartPipeline(long memoryLimit)
    {
        if (!PipelinesAvailable || memoryLimit < 1024L * WindowsWorkerJob.MiB)
            throw new InvalidOperationException("The offline Transformers runtime requires its installed package and a memory limit.");
        var info = new ProcessStartInfo(Package) { UseShellExecute = false, CreateNoWindow = true };
        WorkerEnvironment.Configure(info, training: false);
        return new AppContainerWorker(info, memoryLimit);
    }

    internal static AppContainerWorker Start(ProcessStartInfo info, long memoryLimit)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (info.UseShellExecute || info.ArgumentList is not ["--pipe"] || info.Arguments.Length != 0 ||
            !info.RedirectStandardInput || !info.RedirectStandardOutput || !info.RedirectStandardError ||
            memoryLimit < WindowsWorkerJob.MiB)
            throw new ArgumentException("Only a local pipe worker with a finite memory budget can be launched.");
        var file = Path.GetFileName(info.FileName);
        if (file is not ("InfiniteGPU.Training.Worker.exe" or "InfiniteGPU.Inference.Worker.exe")
#if INFINITEGPU_SANDBOX_TEST
            && file != "InfiniteGPU.SandboxTests.exe"
#endif
            ) throw new InvalidOperationException("Unsupported AppContainer executable.");
        // Recreate the environment even if the caller supplied a preconfigured or reused object.
        WorkerEnvironment.Configure(info, training: file == "InfiniteGPU.Training.Worker.exe");
        return new AppContainerWorker(info, memoryLimit);
    }

    private AppContainerWorker(ProcessStartInfo info, long memoryLimit)
    {
        _profile = new WorkerProfile();
        try
        {
            _image = new WorkerImage(info.FileName, _profile.Identity);
            var input = Channel(PipeDirection.Out);
            Input = input;
            var output = Channel(PipeDirection.In);
            Output = output;
            var error = Channel(PipeDirection.In);
            Error = error;
            (Process, _job) = SandboxLaunch.Start(_profile, _image, info.Environment, memoryLimit, input, output, error);
        }
        catch
        {
            try
            {
                Input?.Dispose();
                Output?.Dispose();
                Error?.Dispose();
                _image?.Dispose();
            }
            finally { _profile.Dispose(); }
            throw;
        }

        static AnonymousPipeServerStream Channel(PipeDirection direction) =>
            new(direction, HandleInheritability.Inheritable, 65536);
    }

    internal long PeakBytes => WindowsWorkerJob.PeakCommit(_job);
    internal void Stop() => _job.Dispose();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            Stop();
            if (!Process.WaitForExit(5000))
            {
                Process.Kill();
                if (!Process.WaitForExit(5000)) throw new TimeoutException("The isolated worker did not exit.");
            }
        }
        finally
        {
            try
            {
                Process.Dispose();
                Input.Dispose();
                Output.Dispose();
                Error.Dispose();
                _image.Dispose();
            }
            finally { _profile.Dispose(); }
        }
    }
}
