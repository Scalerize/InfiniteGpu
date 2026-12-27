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
    internal static bool HasCpuExtension => Extension.Value;
    private readonly AppContainerWorker _worker;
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
        _worker = AppContainerWorker.Start(StartInfo(), budget.ProcessBytes);
        try
        {
            _responses = new(new BufferedStream(_worker.Output, 65536), Encoding.UTF8, leaveOpen: true);
            _commands = new(new BufferedStream(_worker.Input, 65536), Encoding.UTF8, leaveOpen: true);
            _ = DiscardDiagnosticsAsync(_worker.Error);
        }
        catch
        {
            _worker.Dispose();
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

    internal bool HasExited => _worker.Process.HasExited;
    internal int Id => _worker.Process.Id;
    internal string TempDirectory => _worker.TempDirectory;
    internal string ImageDirectory => _worker.ImageDirectory;
    internal long WorkingSet
    {
        get
        {
            try { _worker.Process.Refresh(); return HasExited ? 0 : _worker.Process.WorkingSet64; }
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
                InferenceTensorsPipe.WriteInputs(_commands, inputs, _budget.TensorBytes);
                return InferenceTensorsPipe.ReadResult(_responses, _device, _budget.TensorBytes);
            }, lifetime.Token).ConfigureAwait(false);
            deadline.Check();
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
            string status = _worker.Process.WaitForExit(250) ? $" (0x{_worker.Process.ExitCode:X8})" : string.Empty;
            throw new InvalidOperationException($"The ONNX worker stopped before verifying its AppContainer{status}.");
        }
        catch (IOException)
        {
            throw new InvalidOperationException("The isolated ONNX runtime stopped before returning a result. Check the stage memory budget and driver.");
        }
    }

    internal void Stop() => _worker.Stop();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _worker.Dispose();
    }
}
