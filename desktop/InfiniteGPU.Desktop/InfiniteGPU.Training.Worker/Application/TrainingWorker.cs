using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Training.Infrastructure;
using InfiniteGPU.Contracts.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Training.Application;

internal interface ITrainingEngine
{
    bool SessionReused { get; }
    string? CachedBaseSha256 { get; }
    TrainingCheckpointReportDto Execute(string directory, TrainingJob job, Action<int> progress, CancellationToken token);
}

internal sealed partial class TrainingWorker(
    ITrainingEngine engine, IOptions<TrainingWorkerOptions> configuration, ILogger<TrainingWorker> logger)
{
    internal async Task<int> ExecuteAsync(CancellationToken stopping)
    {
        using var connected = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        var options = configuration.Value;
        int limit = Math.Min(TrainingWire.CommandBytes, options.MaxMessageCharacters);
        (Guid? TaskId, string Graph, string Workload)? scope = null;
        Task<TrainingRequest>? pending = null;

        while (!connected.IsCancellationRequested)
        {
            var started = Stopwatch.GetTimestamp();
            var id = Guid.Empty;
            try
            {
                Send(new TrainingEvent(MaximumMinutes: options.MaxJobMinutes));
                var request = await (pending ?? ReadCommandAsync()).ConfigureAwait(false);
                var job = request.Job;
                id = request.Id;
                var current = (job.Round.TaskId, job.GraphSha256, job.WorkloadSha256);
                if (id == Guid.Empty || request.KeepAlive && job.Round.TaskId.GetValueOrDefault() == Guid.Empty ||
                    scope is not null && scope != current)
                    throw new InvalidDataException("A training session cannot change task or dataset.");
                scope = current;
                Started(logger, id);

                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(connected.Token);
                lifetime.CancelAfter(TimeSpan.FromMinutes(options.MaxJobMinutes));
                var token = lifetime.Token;
                using (var workspace = new TrainingWorkspace(request, options.MaxTensors,
                    options.MaxBatchBytes, engine.CachedBaseSha256))
                {
                    Send(new TrainingEvent(Progress: 0));
                    await workspace.ReceiveAsync(input, token).ConfigureAwait(false);
                    // The Windows job terminates a worker if its parent exits. On Unix a single
                    // lookahead detects a broken pipe during native work without stealing payload bytes.
                    if (!OperatingSystem.IsWindows())
                        pending = Task.Run(ReadCommandAsync, CancellationToken.None);

                    var report = engine.Execute(workspace.Root, job, p => Send(new TrainingEvent(Progress: p)), token);
                    token.ThrowIfCancellationRequested();
                    await using var result = workspace.OpenResult();
                    if (result.Length != report.CheckpointBytes || result.Length < 1 || result.Length > Array.MaxLength)
                        throw new InvalidDataException("Unexpected training result length.");
                    Send(new TrainingEvent(Report: report, SessionReused: engine.SessionReused,
                        CachedBaseSha256: engine.CachedBaseSha256));
                    await result.CopyToAsync(output, TrainingWire.FragmentBytes, token).ConfigureAwait(false);
                    Completed(logger, id, report.SampleCount, report.OptimizerSteps, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }

                // The client must see this trailer before reusing the process or accepting the result.
                Send(new TrainingEvent(Progress: 100));
                if (!request.KeepAlive) return 0;
            }
            catch (Exception exception)
            {
                var code = exception switch
                {
                    OperationCanceledException => "Cancelled",
                    InvalidDataException or FormatException or JsonException => "InvalidArtifact",
                    InvalidOperationException or ArgumentException => "InvalidWorkload",
                    ArithmeticException => "NumericalFailure",
                    IOException or UnauthorizedAccessException => "WorkspaceError",
                    NotSupportedException => "UnsupportedModel",
                    _ => "TrainingFailed"
                };
                Failed(logger, id, code, exception.GetType().Name, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                try { Send(new TrainingEvent(Error: code)); }
                catch (IOException) { }
                return 1;
            }
        }
        return 0;

        void Send(TrainingEvent response) => TrainingWire.SendEvent(output, response);

        async Task<TrainingRequest> ReadCommandAsync()
        {
            try
            {
                return await TrainingWire.ReadAsync(input, TrainingJson.Default.TrainingRequest, limit, connected.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                try { connected.Cancel(); }
                catch (ObjectDisposedException) { }
                throw;
            }
        }
    }

    [LoggerMessage(7100, LogLevel.Information, "Local training {JobId} started")]
    private static partial void Started(ILogger logger, Guid jobId);

    [LoggerMessage(7101, LogLevel.Information,
        "Local training {JobId} finished for {Samples} samples and {Steps} optimizer steps in {ElapsedMs} ms")]
    private static partial void Completed(ILogger logger, Guid jobId, int samples, long steps, double elapsedMs);

    [LoggerMessage(7102, LogLevel.Warning,
        "Local training {JobId} failed with {Code} ({ExceptionType}) in {ElapsedMs} ms")]
    private static partial void Failed(ILogger logger, Guid jobId, string code, string exceptionType, double elapsedMs);
}
