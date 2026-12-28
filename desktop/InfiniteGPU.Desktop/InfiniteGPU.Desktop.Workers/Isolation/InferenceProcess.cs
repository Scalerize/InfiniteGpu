using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.Desktop.Services.Isolation;

/// <summary>Anonymous standard handles are the only transport. No account data or storage links are passed.</summary>
internal sealed class InferenceProcess : IDisposable
{
    internal const string Executable = "InfiniteGPU.Inference.Worker.exe";
    private static readonly Lazy<bool> Extension = new(() =>
    {
        try
        {
            using var image = CpuRuntimeImage.OpenVerified(StartInfo().WorkingDirectory);
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    });
    internal static bool HasCpuExtension => OperatingSystem.IsWindows() && Extension.Value;
    private readonly IDisposable _worker;
    private readonly Process _process;
    private readonly Action _stop;
    private readonly BinaryReader _responses;
    private readonly BinaryWriter _commands;
    private readonly WorkerDevice _device;
    private InferenceBudget _budget;
    private bool _isolated;
    private bool _ready;
    private int _disposed;

    internal InferenceProcess(WorkerDevice device, InferenceBudget budget)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        _device = device;
        _budget = budget;
        if (device.QueryNpuPackages && !device.HasNpuCandidate)
            throw new InvalidOperationException("An NPU catalog requires an eligible target.");
        var worker = AppContainerWorker.Start(StartInfo(), budget.ProcessBytes, device.QueryNpuPackages);
        try
        {
            _worker = worker;
            _process = worker.Process;
            _stop = worker.Stop;
            TempDirectory = worker.TempDirectory;
            ImageDirectory = worker.ImageDirectory;
            _responses = new(new BufferedStream(worker.Output, 65536), Encoding.UTF8, leaveOpen: true);
            _commands = new(new BufferedStream(worker.Input, 65536), Encoding.UTF8, leaveOpen: true);
            _ = DiscardDiagnosticsAsync(worker.Error);
        }
        catch
        {
            worker.Dispose();
            throw;
        }
    }

    internal static ProcessStartInfo StartInfo()
    {
        // The build puts the standalone worker in Inference/. A multi-file desktop
        // publication shares its runtime dependencies from the application root.
        string root = AppContext.BaseDirectory;
        string directory = File.Exists(Path.Combine(root, Executable)) ? root : Path.Combine(root, "Inference");
        if (!File.Exists(Path.Combine(directory, Executable)))
        {
            var host = Path.GetDirectoryName(Environment.ProcessPath);
            if (host != null && File.Exists(Path.Combine(host, "Inference", Executable)))
                directory = Path.Combine(host, "Inference");
            else directory = root;
        }
        var utf8 = new UTF8Encoding(false);
        var info = new ProcessStartInfo
        {
            FileName = Path.Combine(directory, Executable), WorkingDirectory = directory,
            CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8
        };
        if (!File.Exists(info.FileName))
            throw new InvalidOperationException("Missing isolated ONNX runtime. Reinstall this desktop version.");
        info.ArgumentList.Add("--pipe");
        WorkerEnvironment.Configure(info, training: false);
        return info;
    }

    private static async Task DiscardDiagnosticsAsync(Stream stream)
    {
        // Native errors may include filenames, user-provided graph names or driver details.
        try { await stream.CopyToAsync(Stream.Null, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    internal bool HasExited => _process.HasExited;
    internal int Id => _process.Id;
    internal string TempDirectory { get; }
    internal string ImageDirectory { get; }
    internal long WorkingSet
    {
        get
        {
            try { _process.Refresh(); return HasExited ? 0 : _process.WorkingSet64; }
            catch (InvalidOperationException) { return 0; }
        }
    }

    internal async Task<OnnxInferenceResult> ExecuteAsync(byte[] model, IReadOnlyList<NamedOnnxValue> inputs,
        TimeSpan limit, CancellationToken ct, InferenceBudget? replacement = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var deadline = new WorkerDeadline(lifetime, limit);
        // Closing the only job handle interrupts native calls and blocked pipe operations.
        using var registration = lifetime.Token.Register(static process => ((InferenceProcess)process!).Stop(), this);
        try
        {
            var result = await Task.Run(() =>
            {
                deadline.Check();
                if (replacement is { } updated)
                {
                    if (!_ready || updated.ProcessBytes != _budget.ProcessBytes) throw InferenceProtocol.Invalid();
                    _budget = updated;
                    _commands.Write(InferenceProtocol.ReplaceModel);
                    _ready = false;
                }
                if (!_ready)
                {
                    // A fresh worker acknowledges both its token and its Job before any model bytes are sent.
                    if (!_isolated)
                    {
                        InferenceProtocol.Expect(_responses, WorkerStatus.Isolated);
                        _isolated = true;
                    }
                    InferenceProtocol.WriteStartup(_commands, _device, _budget, model);
                    InferenceProtocol.Expect(_responses, WorkerStatus.Ready);
                    _ready = true;
                }
                int inputBytes = InferenceTensorsPipe.WriteInputs(_commands, inputs, _budget.TensorBytes);
                return InferenceTensorsPipe.ReadResult(_responses, _device, _budget.TensorBytes, inputBytes);
            }, lifetime.Token).ConfigureAwait(false);
            deadline.Check();
            if (_device.TrainingAccelerator &&
                (result.AcceleratorBytes <= 0 || result.AcceleratorBytes > _budget.GraphBytes ||
                 result.ComputeSeconds <= 0))
                throw InferenceProtocol.Invalid();
            return result with { WorkingBytes = WorkingSet };
        }
        catch (Exception error) when (lifetime.IsCancellationRequested && error is not OutOfMemoryException)
        {
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("The isolated ONNX runtime reached the execution time limit.");
        }
        catch (IOException) when (!_isolated)
        {
            // Report the launch phase, never the child diagnostic stream or a local path.
            string status = _process.WaitForExit(250) ? $" (0x{_process.ExitCode:X8})" : string.Empty;
            throw new InvalidOperationException($"The ONNX worker stopped before verifying its AppContainer{status}.");
        }
        catch (IOException)
        {
            throw new InvalidOperationException("The isolated ONNX runtime stopped before returning a result. Check the stage memory budget and driver.");
        }
    }

    internal void Stop() => _stop();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _worker.Dispose();
    }
}
