using System.Security.Cryptography;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Training.Application;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace InfiniteGPU.Training.Infrastructure;

internal sealed class OrtTrainingEngine(IOptions<TrainingWorkerOptions> configuration) : ITrainingEngine, IDisposable
{
    private readonly TrainingWorkerOptions _options = configuration.Value;
    private OrtTrainingSession? _active;
    public bool SessionReused { get; private set; }
    public string? CachedBaseSha256 => _active?.BaseSha256;

    public TrainingCheckpointReportDto Execute(string directory, TrainingJob job, Action<int> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ValidateCommand(job);

        var files = new TrainingPaths(directory);
        if (!Directory.Exists(directory) || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint) ||
            File.Exists(files.Output))
            throw new InvalidDataException("Expected a fresh local training workspace.");

        ValidateInputFiles(files, job);
        token.ThrowIfCancellationRequested();
        OrtEnv.Instance().DisableTelemetryEvents();
        progress(5);
        var training = TrainingModelGuard.Verify(files.Model, requireMeanLoss: job.Round.IsSynchronous);
        if (job.Step == null) TrainingModelGuard.VerifyBatches(training, job);
        var optimizer = TrainingModelGuard.Verify(files.Optimizer, requireSgd: job.Round.IsSynchronous);
        if (files.Evaluation is not null) TrainingModelGuard.Verify(files.Evaluation);

        var reusable = job.LearningRate.HasValue && TrainingModelGuard.CanReuse(training, optimizer);
        if (job.Round.BaseCheckpoint is not null && !reusable)
            throw new InvalidDataException("A compact checkpoint requires deterministic stateless SGD.");
        SessionReused = _active is not null && _active.CanRefresh(job);
        if (!SessionReused)
        {
            _active?.Dispose();
            _active = null;
            if (job.Round.ParameterParentSha256 is not null &&
                (job.Round.BaseCheckpoint is not { } basis || new FileInfo(files.Basis).Length != basis.Bytes ||
                 !SameDigest(Digest(files.Basis), basis.Sha256)))
                throw new InvalidDataException("The immutable base checkpoint failed verification.");
            _active = new OrtTrainingSession(files, job, _options.IntraOpThreads, reusable);
        }

        var active = _active!;
        active.RestoreGlobal(files, job, token);
        var weighted = job.GradientAccumulationSteps > 1 && reusable && TrainingModelGuard.HasMeanLoss(training);
        var report = job switch
        {
            { Step: not null } => GradientUpdate.Apply(files, active, job, progress, token),
            { ShardIndex: -1 } => Aggregate(files, active, job, progress, token),
            _ => Train(files, active, job, weighted, progress, token)
        };
        active.MarkUpdated(report);
        progress(90);
        return report;
    }

    public void Dispose() => _active?.Dispose();

    private void ValidateCommand(TrainingJob job)
    {
        TrainingShardPlanner.ValidateRound(job.Round);
        if (job.ShardCount is < 1 or > TrainingBarrier.MaximumWorkers ||
            job.ShardIndex < -1 || job.ShardIndex >= job.ShardCount ||
            job.TotalSamples < job.ShardCount || job.BatchSize < 0 ||
            job.GradientAccumulationSteps < 1 || job.LearningRate is <= 0 ||
            job.Round.IsSynchronous && (job.Round.GlobalBatchSize != job.BatchSize ||
                job.GradientAccumulationSteps != 1 || !job.LearningRate.HasValue) ||
            !TrainingShardPlanner.IsDigest(job.SourceSha256) ||
            !TrainingShardPlanner.IsDigest(job.WorkloadSha256) ||
            !TrainingShardPlanner.IsDigest(job.GraphSha256) ||
            (job.Round.ExpectedSamples is { } count && job.TotalSamples != count) ||
            (job.Round.ExpectedWorkloadSha256 is { } workload && !SameDigest(job.WorkloadSha256, workload)) ||
            (job.Round.ExpectedSourceSha256 is { } seed && !SameDigest(job.SourceSha256, seed)))
            throw new InvalidOperationException("Inconsistent training command.");

        if (!TrainingBatches.ValidInputCount(job, _options.MaxTensors))
            throw new InvalidOperationException("Invalid training tensor or checkpoint count.");
        if (job.Step != null) GradientUpdate.Validate(job);
        if (job.ShardIndex == -1)
        {
            if (job.ShardCount < 2 && !job.Round.IsSynchronous)
                throw new InvalidOperationException("An aggregation needs a complete list of checkpoints.");
            var first = job.Round.Workers[0];
            if (job.TotalSamples != first.TotalSampleCount || !SameDigest(job.GraphSha256, first.GraphSha256) ||
                !SameDigest(job.WorkloadSha256, first.WorkloadSha256) || !SameDigest(job.SourceSha256, first.SourceSha256))
                throw new InvalidOperationException("Stale training aggregation.");
        }
    }

    private static void ValidateInputFiles(TrainingPaths files, TrainingJob job)
    {
        Span<byte> digestPair = stackalloc byte[64];
        using (var stream = File.OpenRead(files.Model))
            SHA256.HashData(stream, digestPair[..32]);
        using (var stream = File.OpenRead(files.Optimizer))
            SHA256.HashData(stream, digestPair[32..]);
        if (!SameDigest(Convert.ToHexString(SHA256.HashData(digestPair)), job.GraphSha256) ||
            !SameDigest(Digest(files.Source), job.SourceSha256))
            throw new InvalidDataException("The graph or source checkpoint changed.");
    }

    private TrainingCheckpointReportDto Train(
        TrainingPaths files, OrtTrainingSession active, TrainingJob job, bool weighted, Action<int> progress, CancellationToken token)
    {
        var (_, samples) = TrainingShardPlanner.ComputeRange(job.Round, job.TotalSamples, job.ShardIndex, job.ShardCount);
        var batchSize = job.BatchSize == 0 ? samples : Math.Min(job.BatchSize, samples);
        var (totalBatches, optimizerSteps) = TrainingShardPlanner.ComputeSteps(samples,
            job.Round.EpochCount, batchSize, job.GradientAccumulationSteps);
        var session = active.Session;
        if (job.LearningRate is { } rate)
            session.SetLearningRate((float)rate);
        var average = weighted ? new MeanSgd(session, (float)job.LearningRate!.Value, batchSize) : null;

        using var dataset = new TrainingBatches(files.Directory, job, session.InputNames(true),
            samples, _options.MaxBatchBytes);
        var lastProgress = 5;
        long steps = 0, batches = 0, observations = 0;
        double mean = 0;
        for (var epoch = 0; epoch < job.Round.EpochCount; ++epoch)
        {
            dataset.Rewind();
            var accumulated = 0;
            for (var offset = 0; offset < samples;)
            {
                token.ThrowIfCancellationRequested();
                var count = Math.Min(batchSize, samples - offset);
                if (accumulated == 0)
                    session.LazyResetGrad();
                using var fullBatches = average?.BeforeTail(accumulated, count);

                // Labels are inputs to the loss graph. Never pass labels as output buffers.
                using var results = session.TrainStep(dataset.Read(count));
                var loss = ScalarLoss(results.First());
                observations += count;
                mean += (loss - mean) * ((double)count / observations);
                offset += count;
                accumulated++;
                if (accumulated == job.GradientAccumulationSteps || offset == samples)
                {
                    if (average == null) session.OptimizerStep();
                    else average.Apply(accumulated, count, fullBatches, token);
                    ++steps;
                    accumulated = 0;
                }
                var percentage = 5 + (int)(80d * ++batches / totalBatches);
                if (percentage > lastProgress) progress(lastProgress = percentage);
            }
        }

        if (batches != totalBatches || steps != optimizerSteps || !double.IsFinite(mean))
            throw new ArithmeticException("Training did not finish with a finite loss.");

        token.ThrowIfCancellationRequested();
        var distributed = job.ShardCount > 1 || job.Round.IsSynchronous;
        using (var parameters = session.ToBuffer(true))
        {
            var values = parameters.GetTensorDataAsSpan<float>();
            ValidateFinite(values, token);
            if (distributed)
                TrainableCheckpoint.Write(files.Output, job, values);
        }

        // Local optimizers reset at each barrier. A single-device resume also retains optimizer state.
        if (!distributed)
            CheckpointState.SaveCheckpoint(active.State, files.Output, true);
        var report = new TrainingCheckpointReportDto
        {
            Encoding = distributed ? TrainingCheckpointEncoding.TrainableParameters : TrainingCheckpointEncoding.Complete,
            RoundIndex = job.Round.Index, ShardIndex = job.ShardIndex,
            SampleCount = samples, TotalSampleCount = job.TotalSamples,
            BatchCount = batches, OptimizerSteps = steps, MeanLoss = mean,
            SourceSha256 = job.SourceSha256, WorkloadSha256 = job.WorkloadSha256,
            GraphSha256 = job.GraphSha256, CheckpointSha256 = Digest(files.Output),
            CheckpointBytes = new FileInfo(files.Output).Length,
            ReusableBaseBytes = active.BaseBytes
        };
        TrainingBarrier.ValidateWorker(job.Round, job.ShardIndex, job.ShardCount,
            job.BatchSize, job.GradientAccumulationSteps, report);
        return report;
    }

    private static TrainingCheckpointReportDto Aggregate(
        TrainingPaths files, OrtTrainingSession active, TrainingJob job, Action<int> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var session = active.Session;
        using (var parameters = session.ToBuffer(true))
        {
            TrainableCheckpoint.Merge(files.Directory, job, parameters.GetTensorMutableDataAsSpan<float>(), progress, token);
            session.FromBuffer(parameters, true);
            if (job.Round.WritesCompact)
                TrainableCheckpoint.Write(files.Output, job, parameters.GetTensorDataAsSpan<float>());
        }
        if (!job.Round.WritesCompact)
            CheckpointState.SaveCheckpoint(active.State, files.Output, false);
        return TrainingBarrier.Summarize(job.Round, job.ShardCount, job.BatchSize, job.GradientAccumulationSteps,
            job.Round.Workers, Digest(files.Output), new FileInfo(files.Output).Length);
    }

    private static double ScalarLoss(OrtValue value)
    {
        var info = value.GetTensorTypeAndShape();
        if (info.ElementCount != 1)
            throw new InvalidDataException("The training graph must report a scalar loss as its first output.");
        var loss = info.ElementDataType switch
        {
            TensorElementType.Float => value.GetTensorDataAsSpan<float>()[0],
            TensorElementType.Double => value.GetTensorDataAsSpan<double>()[0],
            _ => throw new NotSupportedException("The training loss must be a scalar float or double.")
        };
        return double.IsFinite(loss) ? loss : throw new ArithmeticException("Non-finite training loss.");
    }

    private static void ValidateFinite(ReadOnlySpan<float> values, CancellationToken token)
    {
        if (values.IsEmpty)
            throw new InvalidDataException("The checkpoint contains no trainable parameters.");
        for (var i = 0; i < values.Length; ++i)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            if (!float.IsFinite(values[i])) throw new ArithmeticException("Non-finite training parameters.");
        }
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool SameDigest(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
