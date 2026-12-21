using InfiniteGPU.Contracts.Models;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.Training.Infrastructure;

/// <summary>
/// Cache deterministic, stateless SGD in a single task. The complete base is immutable. A new task,
/// graph or dataset always requires a fresh native session. No optimizer moments cross a barrier.
/// </summary>
internal sealed class OrtTrainingSession : IDisposable
{
    private readonly SessionOptions _options;
    private readonly Guid? _taskId;
    private readonly string _graph;
    private readonly string _workload;
    private string? _loaded;
    private string _origin;

    public CheckpointState State { get; }
    public TrainingSession Session { get; }
    public string? BaseSha256 { get; }
    public long BaseBytes { get; }

    internal OrtTrainingSession(TrainingPaths files, TrainingJob job, int threads, bool reusable)
    {
        _taskId = job.Round.TaskId;
        _graph = job.GraphSha256;
        _workload = job.WorkloadSha256;
        _loaded = _origin = job.Round.BaseCheckpoint?.Sha256 ?? job.SourceSha256;
        var source = job.Round.ParameterParentSha256 is null ? files.Source : files.Basis;
        if (reusable && _taskId.HasValue)
        {
            BaseSha256 = _origin;
            BaseBytes = new FileInfo(source).Length;
        }
        _options = new SessionOptions
        {
            IntraOpNumThreads = threads,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
        try
        {
            _options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
            _options.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
            State = CheckpointState.LoadCheckpoint(source);
            Session = files.Evaluation is { } eval
                ? new TrainingSession(_options, State, files.Model, eval, files.Optimizer)
                : new TrainingSession(State, files.Model, files.Optimizer);
        }
        catch
        {
            Session?.Dispose();
            State?.Dispose();
            _options.Dispose();
            throw;
        }
    }

    internal bool CanRefresh(TrainingJob job)
    {
        if (BaseSha256 is null || !job.LearningRate.HasValue || job.Round.TaskId != _taskId ||
            job.WorkloadSha256 != _workload || job.GraphSha256 != _graph)
            return false;
        if (job.Round.ParameterParentSha256 is not null)
            return job.Round.BaseCheckpoint!.Sha256.Equals(BaseSha256, StringComparison.OrdinalIgnoreCase);
        return job.SourceSha256 == _loaded || job.ShardIndex == -1 && job.SourceSha256 == _origin;
    }

    internal void RestoreGlobal(TrainingPaths files, TrainingJob job, CancellationToken token)
    {
        if (job.Round.ParameterParentSha256 is null || job.SourceSha256 == _loaded) return;
        // A reducer overwrites all trainable parameters. Only a trainer needs to restore that vector.
        if (job.ShardIndex == -1) return;
        using var parameters = Session.ToBuffer(true);
        TrainableCheckpoint.ReadGlobal(files.Source, job, parameters.GetTensorMutableDataAsSpan<float>(), token);
        Session.FromBuffer(parameters, true);
        _loaded = _origin = job.SourceSha256;
    }

    internal void MarkUpdated(TrainingCheckpointReportDto report)
    {
        _origin = report.SourceSha256;
        _loaded = report.ShardIndex == -1 || report.Encoding == TrainingCheckpointEncoding.Complete
            ? report.CheckpointSha256 : null;
    }

    public void Dispose()
    {
        Session.Dispose();
        State.Dispose();
        _options.Dispose();
    }
}

internal sealed class TrainingPaths(string directory)
{
    public string Directory { get; } = directory;
    public string Model { get; } = Path.Combine(directory, TrainingFiles.Model);
    public string Optimizer { get; } = Path.Combine(directory, TrainingFiles.Optimizer);
    public string Source { get; } = Path.Combine(directory, TrainingFiles.Source);
    public string Basis { get; } = Path.Combine(directory, TrainingFiles.Basis);
    public string Output { get; } = Path.Combine(directory, TrainingFiles.Output);
    public string? Evaluation { get; } = File.Exists(Path.Combine(directory, TrainingFiles.Evaluation))
        ? Path.Combine(directory, TrainingFiles.Evaluation)
        : null;
}
