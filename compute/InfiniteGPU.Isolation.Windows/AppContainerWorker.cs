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
internal sealed partial class AppContainerWorker : IDisposable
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

    private static string Package => Path.Combine(AppContext.BaseDirectory, "Language", "InfiniteGPU.Node.exe");
    internal static bool PipelinesAvailable => File.Exists(Package) &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "Language", "InfiniteGPU.Pipelines.dll"));

    private static string CapturePackage => CaptureImage.Package(AppContext.BaseDirectory);
    internal static string CaptureDigest => CaptureImage.Digest(CapturePackage);

    internal static AppContainerWorker StartCapture(long memoryLimit, Action<string> prepare, CancellationToken ct,
        LocalModuleApproval? approval = null)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        ct.ThrowIfCancellationRequested();
        if (memoryLimit < WindowsWorkerJob.MiB || !File.Exists(CapturePackage))
            throw new InvalidOperationException("Install the latest desktop app to import this model.");
        var info = ComputeWorker(CapturePackage, memoryLimit);
        info.Environment["OMP_NUM_THREADS"] = info.Environment["MKL_NUM_THREADS"] = "1";
        return new AppContainerWorker(info, memoryLimit, stage: prepare, ct: ct, approval: approval);
    }

    internal static AppContainerWorker StartVocabulary(Action<string> prepare, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        ct.ThrowIfCancellationRequested();
        if (!PipelinesAvailable) throw new InvalidOperationException("The C# tokenizer runtime is missing.");
        const long memory = 1L << 30;
        var info = ComputeWorker(Package, memory);
        info.Environment["TOKENIZERS_PARALLELISM"] = "false";
        return new AppContainerWorker(info, memory, stage: prepare, ct: ct, decodeText: true);
    }

    internal static AppContainerWorker StartPipeline(long memoryLimit)
    {
        if (!PipelinesAvailable || memoryLimit <= 0)
            throw new InvalidOperationException("The C# pipeline runtime requires an installed node and memory budget.");
        return new AppContainerWorker(ComputeWorker(Package, memoryLimit), memoryLimit);
    }

    private static ProcessStartInfo ComputeWorker(string binary, long memoryLimit)
    {
        var info = new ProcessStartInfo(binary) { UseShellExecute = false, CreateNoWindow = true };
        WorkerEnvironment.Configure(info, training: false);
        // Independent windows and expert routing both produce many distinct matrix shapes.
        // Limit cached primitives proportionally to the worker's memory reservation.
        info.Environment["ONEDNN_PRIMITIVE_CACHE_CAPACITY"] = Math.Max(1L, memoryLimit / (8 * WindowsWorkerJob.MiB))
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
        return info;
    }

    internal static AppContainerWorker StartDecoder(long memoryLimit, int threads)
    {
        if (memoryLimit < WindowsWorkerJob.MiB) throw new ArgumentOutOfRangeException(nameof(memoryLimit));
        if (threads < 1) throw new ArgumentOutOfRangeException(nameof(threads));
        var binary = Path.Combine(AppContext.BaseDirectory, "InfiniteGPU.Node.exe");
        var info = ComputeWorker(binary, memoryLimit);
        // The native runtime can initialize thread pools before torch.set_num_threads.
        var count = Math.Min(threads, Environment.ProcessorCount).ToString(System.Globalization.CultureInfo.InvariantCulture);
        info.Environment["OMP_NUM_THREADS"] = count;
        info.Environment["MKL_NUM_THREADS"] = count;
        return new AppContainerWorker(info, memoryLimit, decoder: true);
    }

    internal static AppContainerWorker Start(ProcessStartInfo info, long memoryLimit, bool npuCatalog = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (info.UseShellExecute || info.ArgumentList is not ["--pipe"] || info.Arguments.Length != 0 ||
            !info.RedirectStandardInput || !info.RedirectStandardOutput || !info.RedirectStandardError ||
            memoryLimit < WindowsWorkerJob.MiB)
            throw new ArgumentException("Only a local pipe worker with a finite memory budget can be launched.");
        var file = Path.GetFileName(info.FileName);
        if (file is not ("InfiniteGPU.Training.Worker.exe" or "InfiniteGPU.Inference.Worker.exe" or "InfiniteGPU.JavaScript.Worker.exe"))
            throw new InvalidOperationException("Unsupported AppContainer executable.");
        if (npuCatalog && file != "InfiniteGPU.Inference.Worker.exe")
            throw new InvalidOperationException("Only isolated inference can use the Windows ML catalog.");
        // Recreate the environment even if the caller supplied a preconfigured or reused object.
        WorkerEnvironment.Configure(info, training: file == "InfiniteGPU.Training.Worker.exe");
        return new AppContainerWorker(info, memoryLimit, npuCatalog: npuCatalog);
    }

    private AppContainerWorker(ProcessStartInfo info, long memoryLimit, bool decoder = false,
        Action<string>? stage = null, CancellationToken ct = default, LocalModuleApproval? approval = null,
        bool decodeText = false, bool npuCatalog = false)
    {
        _profile = new WorkerProfile();
        try
        {
            _image = new WorkerImage(info.FileName, _profile.Identity, stage != null && !decodeText, ct);
            stage?.Invoke(_profile.Temporary);
            ct.ThrowIfCancellationRequested();
            var input = Channel(PipeDirection.Out);
            Input = input;
            var output = Channel(PipeDirection.In);
            Output = output;
            var error = Channel(PipeDirection.In);
            Error = error;
            (Process, _job) = SandboxLaunch.Start(_profile, _image, info.Environment, memoryLimit, input, output, error,
                decoder, approval, decodeText, npuCatalog);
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
