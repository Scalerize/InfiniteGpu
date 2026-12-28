using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Training;

namespace InfiniteGPU.Desktop.Services.Training;

/// <summary>One isolated ORT process. Commands are serialized and never carry storage or authentication tokens.</summary>
internal sealed class TrainingProcess : IDisposable
{
    private readonly Process _process;
    private readonly AppContainerWorker? _sandbox;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly Task _diagnostics;
    private readonly TimeSpan _transferTimeout;
    private int _disposed;
    private int _interrupted;

    public bool HasExited => _process.HasExited;
    public bool SessionReused { get; private set; }
    public string? CachedBaseSha256 { get; private set; }
    internal static bool Available => File.Exists(Executable());

    private static string Executable()
    {
        var executable = OperatingSystem.IsWindows() ? "InfiniteGPU.Training.Worker.exe" : "InfiniteGPU.Training.Worker";
        // Self-extracting single-file bundles can use a temporary AppContext.BaseDirectory.
        var app = Path.GetDirectoryName(Environment.ProcessPath);
        var directory = Path.Combine(app ?? AppContext.BaseDirectory, "Training");
        if (!File.Exists(Path.Combine(directory, executable)))
            directory = Path.Combine(AppContext.BaseDirectory, "Training");
        return Path.Combine(directory, executable);
    }

    internal TrainingProcess(TimeSpan? transferTimeout = null, long memoryLimit = long.MaxValue)
    {
        _transferTimeout = transferTimeout ?? TimeSpan.FromMinutes(1);
        if (_transferTimeout <= TimeSpan.Zero || _transferTimeout > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(transferTimeout));
        var executable = Executable();
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        startInfo.ArgumentList.Add("--pipe");

        if (!File.Exists(startInfo.FileName))
            throw new InvalidOperationException("The ONNX training worker is missing. Reinstall the desktop application.");

        if (OperatingSystem.IsWindows())
        {
            _sandbox = AppContainerWorker.Start(startInfo, Math.Min(memoryLimit, WindowsWorkerJob.HostCeiling()));
            _process = _sandbox.Process;
            _input = _sandbox.Input;
            _output = _sandbox.Output;
            _diagnostics = DrainAsync(_sandbox.Error);
        }
        else
        {
            WorkerEnvironment.Configure(startInfo, training: true);
            _process = Process.Start(startInfo) ?? throw new InvalidOperationException("Unable to start the training worker.");
            _input = _process.StandardInput.BaseStream;
            _output = _process.StandardOutput.BaseStream;
            _diagnostics = DrainAsync(_process.StandardError.BaseStream);
        }
    }

    private static async Task DrainAsync(Stream stream)
    {
        // ORT diagnostics can include graph names and local paths. Never forward them to remote telemetry.
        try { await stream.CopyToAsync(Stream.Null, CancellationToken.None).ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
    }

    public async Task<TrainingCheckpoint> ExecuteAsync(TrainingRequest request, TrainingInputs payload,
        Func<int, CancellationToken, Task>? reportProgress, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var token = lifetime.Token;
        var completed = false;
        var acknowledged = false;
        SessionReused = false;
        try
        {
            var transfer = new WorkerDeadline(lifetime, _transferTimeout);
            using var interrupt = token.Register(static state => ((TrainingProcess)state!).Interrupt(), this);

            // The child checks the sandbox token and job before receiving any model or metadata.
            var ready = await ReadEventAsync(token).ConfigureAwait(false);
            transfer.Check();
            if (ready.MaximumMinutes is not { } maximum || maximum is < 1 or > 10_080 ||
                ready != new TrainingEvent(MaximumMinutes: maximum))
                throw new InvalidDataException("Invalid training worker startup.");
            await TrainingWire.WriteRequestAsync(_input, request, token).ConfigureAwait(false);
            if (await ReadEventAsync(token).ConfigureAwait(false) != new TrainingEvent(Progress: 0))
                throw new InvalidDataException("Missing training worker acknowledgment.");

            transfer.Check();
            // Cooperative cancellation in ORT cannot interrupt a hung native operator. Enforce it in the parent too.
            acknowledged = true;
            var operation = new WorkerDeadline(deadline, TimeSpan.FromMinutes(maximum));
            // A blocked pipe cannot occupy an entire training day. Give each shard its own
            // transfer budget without extending the overall native execution deadline.
            await payload.SendAsync(_input, request, token, () =>
            {
                operation.Check();
                transfer.Check();
                transfer = new WorkerDeadline(lifetime, _transferTimeout);
            }).ConfigureAwait(false);
            operation.Check();
            transfer.Check();
            lifetime.CancelAfter(Timeout.InfiniteTimeSpan);

            long start = Stopwatch.GetTimestamp();
            var lastProgress = 0;
            while (true)
            {
                var response = await ReadEventAsync(token).ConfigureAwait(false);
                operation.Check();
                if (response.Progress is { } progress && progress > lastProgress && progress <= 90 &&
                    response == new TrainingEvent(Progress: progress))
                {
                    lastProgress = progress;
                    if (reportProgress is not null) await reportProgress(progress, token).ConfigureAwait(false);
                    continue;
                }

                if (lastProgress != 90 || response.Report is not { } report ||
                    response.Progress is not null || response.MaximumMinutes is not null ||
                    response.CachedBaseSha256 is { } digest && !TrainingShardPlanner.IsDigest(digest))
                    throw new InvalidDataException("Invalid training worker response.");
                double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
                transfer = new WorkerDeadline(lifetime, _transferTimeout);
                var result = await payload.ReceiveAsync(_output, request.Job, report, token).ConfigureAwait(false);
                if (await ReadEventAsync(token).ConfigureAwait(false) != new TrainingEvent(Progress: 100))
                    throw new InvalidDataException("Missing training transfer confirmation.");
                if (!request.KeepAlive)
                {
                    if (!OperatingSystem.IsWindows()) _process.StandardInput.Close();
                    await _process.WaitForExitAsync(token).ConfigureAwait(false);
                    if (_process.ExitCode != 0) throw Error(null);
                }

                operation.Check();
                transfer.Check();
                SessionReused = response.SessionReused;
                CachedBaseSha256 = response.CachedBaseSha256;
                completed = true;
                var peak = OperatingSystem.IsWindows() ? _sandbox?.PeakBytes ?? 0 : 0;
                return result with { ComputeSeconds = seconds, WorkingBytes = peak };
            }
        }
        catch (Exception error) when (lifetime.IsCancellationRequested &&
            error is OperationCanceledException or IOException or ObjectDisposedException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Error(!acknowledged ? "StartupTimeout" : deadline.IsCancellationRequested ? "Cancelled" : "TransferTimeout");
        }
        catch (EndOfStreamException) { throw Error(null); }
        catch (JsonException) { throw Error(null); }
        finally
        {
            if (!completed)
            {
                Interrupt();
                try
                {
                    await Task.WhenAll(_process.WaitForExitAsync(CancellationToken.None), _diagnostics)
                        .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (TimeoutException) { } // The owning launcher still enforces termination on Dispose.
            }
        }
    }

    private async Task<TrainingEvent> ReadEventAsync(CancellationToken token)
    {
        var response = await TrainingWire.ReadAsync(_output, TrainingJson.Default.TrainingEvent,
            TrainingWire.EventBytes, token).ConfigureAwait(false);
        if (response.Error is { } code) throw Error(code);
        return response;
    }

    private void Interrupt()
    {
        if (Interlocked.Exchange(ref _interrupted, 1) != 0) return;
        if (OperatingSystem.IsWindows()) _sandbox!.Stop();
        else
        {
            // Linux workers watch EOF while computing. Allow the private workspace to be
            // removed cooperatively before resorting to termination of a stuck native call.
            try { _process.StandardInput.Close(); }
            catch (IOException) { }
            if (!_process.WaitForExit(500)) Kill();
        }
    }

    private static InvalidOperationException Error(string? code) => new(code switch
    {
        "InvalidArtifact" => "Invalid ONNX training artifact or training tensor.",
        "InvalidWorkload" => "The training configuration or checkpoint set is inconsistent.",
        "UnsupportedModel" => "The worker does not support this model or data type.",
        "NumericalFailure" => "Training produced non-finite loss or parameters.",
        "WorkspaceError" => "The worker could not read or write local training files.",
        "Cancelled" => "The training worker reached its execution time limit.",
        "StartupTimeout" => "The training worker did not acknowledge the assignment in time.",
        "TransferTimeout" => "A training artifact exceeded the local transfer deadline.",
        _ => "The ONNX training process failed."
    });

    private void Kill()
    {
        if (_process.HasExited) return;
        try { _process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (_process.HasExited) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (OperatingSystem.IsWindows()) _sandbox!.Dispose();
        else
        {
            try { Kill(); }
            finally { _process.Dispose(); }
        }
    }
}
