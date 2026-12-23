using System.Text;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Language.Application;

public sealed class InsufficientFundsException : Exception;
internal sealed class LanguageReplayConflict() : InvalidOperationException("Task ID belongs to another request.");

public sealed class LanguageTaskHandler(AppDbContext db, LanguageStore store, ModelCatalog catalog, DispatchWakeup wakeup,
    TaskArtifactStorage storage, RecentRoutes routes,
    IOptions<LanguageOptions> options, ILogger<LanguageTaskHandler> logger)
{
    private readonly LanguageOptions _limits = options.Value;

    public async Task<LanguagePlanDto> PreviewAsync(LanguageTaskRequest request, string owner, CancellationToken ct)
    {
        if (await TaskAccounts.ActiveBalance(db, owner, ct) == null) throw new UnauthorizedAccessException();
        return (await PrepareAsync(request, owner, ct)).Plan;
    }

    public async Task<TaskDto> CreateAsync(LanguageTaskRequest request, string owner, CancellationToken ct)
    {
        if (request.MaxTrainingSteps == null && request.QuoteId == null && request.MaxCostUsd == null)
            return (await AdmitAsync(request, owner, null, ct)).Job;
        if (request.Type != TaskType.Train || request.MaxTrainingSteps == null ||
            (store.Personal ? request.MaxCostUsd != 0 : request.MaxCostUsd is not > 0)
            || string.IsNullOrEmpty(request.QuoteId))
            throw new ArgumentException("Supply the accepted training limit, price and quote.");
        // Reissuing an identical quote must not create another training run.
        var fingerprint = System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(request with { QuoteId = null }, LanguageStore.Json));
        return (await AdmitAsync(request, owner, Convert.ToHexString(fingerprint), ct)).Job;
    }

    internal async Task<(TaskDto Job, bool Replayed)> AdmitAsync(LanguageTaskRequest request, string owner,
        string? submissionSha256, CancellationToken ct)
    {
        if (request.TaskId == Guid.Empty) throw new ArgumentException("Task ID is required.");
        var account = await TaskAccounts.Submission(db, owner, request.TaskId, ct) ?? throw new UnauthorizedAccessException();
        if (account.ExistingDigest != null)
        {
            if (account.ExistingDigest != (submissionSha256 ?? "")) throw new LanguageReplayConflict();
            var existing = await store.FindAsync(request.TaskId, owner, ct) ?? throw new LanguageReplayConflict();
            return (Replay(request, existing, submissionSha256), true);
        }
        if (!store.Personal && account.Balance <= 0) throw new InsufficientFundsException();
        var prepared = await PrepareAsync(request, owner, ct);
        if (request.DatasetBytes > 0)
        {
            if (request.DatasetSha256 is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit) ||
                !ArtifactReference.TryParse(request.DatasetUrl, out var file) || file.TaskId != request.TaskId ||
                file.FileType != TaskUploadFileType.Input || file.InputName != "dataset" ||
                file.FileExtension != (request.JsonLines ? "jsonl" : "txt"))
                throw new ArgumentException("Upload a line-delimited training file with a SHA-256 digest.");
            var bytes = await storage.SizeAsync(file, owner, ct);
            if (bytes != request.DatasetBytes) throw new ArgumentException("Unexpected training file size.");
        }
        try
        {
            var job = await store.InsertAsync(owner, request, prepared, ct, submissionSha256);
            wakeup.Signal();
            logger.LogInformation("Created model task {TaskId} for {Stages} workers. Queued {Queued}, reserved bytes {Memory}",
                job.Id, prepared.Job.Layers.Length, prepared.Plan.Queued, job.RequiredRamBytes);
            var result = TaskHub.BuildTaskDto(job);
            result.ModelUrl = job.OnnxModelBlobUri!;
            return (result, false);
        }
        catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 })
        {
            db.ChangeTracker.Clear();
            if (await store.FindAsync(request.TaskId, owner, ct) is { } found)
                return (Replay(request, found, submissionSha256), true);
            throw new LanguageReplayConflict();
        }
    }

    private TaskDto Replay(LanguageTaskRequest request, SavedTask saved, string? submissionSha256)
    {
        if (saved.Personal != store.Personal || saved.SubmissionSha256 != submissionSha256 ||
            saved.Spec.Length == 0 || request.Type != saved.Type ||
            JsonSerializer.Deserialize<LanguageSpec>(saved.Spec, LanguageStore.Json) is not { } spec ||
            JsonSerializer.Deserialize<LanguageParameters>(saved.Parameters, LanguageStore.Json) is not { } parameters ||
            parameters.Prompt != request.Prompt || parameters.DatasetUrl != request.DatasetUrl ||
            parameters.DatasetSha256 != request.DatasetSha256 ||
            !(parameters.Stop ?? []).SequenceEqual(request.Stop ?? [], StringComparer.Ordinal) ||
            spec.Job.JsonLines != request.JsonLines || spec.Job.SequencesPerStep != request.SequencesPerStep ||
            spec.Job.DatasetBytes != request.DatasetBytes ||
            request.Precision != "auto" && request.Precision != (spec.Job.Workload.WeightBytes == 2 ? "bfloat16" : "float32") ||
            spec.Job.Model.Repository != request.Model || request.Revision != null && request.Revision != spec.Job.Model.Commit ||
            (request.Name?.Trim() ?? request.Model) != saved.Name || request.WorkerCount > 0 && request.WorkerCount != saved.Count ||
            spec.ResumeFromTaskId != request.ResumeFromTaskId || request.ContextTokens > 0 && request.ContextTokens != spec.Job.Workload.ContextTokens ||
            request.Type == TaskType.Train && (spec.Job.Epochs != request.Epochs || spec.Job.LearningRate != request.LearningRate ||
                spec.Job.Workload.AdapterRank != request.AdapterRank) ||
            request.Type == TaskType.Inference && request.MaxNewTokens != spec.Job.MaxNewTokens)
            throw new LanguageReplayConflict();
        return new TaskDto { Id = saved.Id, Name = saved.Name, ModelUrl = saved.Model!, Type = saved.Type,
            CreatedAt = saved.CreatedAt, Status = saved.Status, SubtasksCount = saved.Count, Personal = saved.Personal };
    }

    private async Task<PreparedJob> PrepareAsync(LanguageTaskRequest request, string owner, CancellationToken ct)
    {
        if (!Enum.IsDefined(request.Type) || request.WorkerCount < 0 || request.WorkerCount > _limits.MaxWorkers ||
            request.Name?.Length > 256 || request.Prompt == null ||
            request.DatasetBytes < 0 || request.DatasetBytes > _limits.MaxDatasetMiB * 1048576L ||
            (request.DatasetBytes > 0 ? request.Prompt.Length != 0 :
                string.IsNullOrWhiteSpace(request.Prompt) || Encoding.UTF8.GetByteCount(request.Prompt) > _limits.MaxPromptBytes ||
                request.DatasetUrl != null || request.DatasetSha256 != null) ||
            request.ContextTokens < 0 || request.ContextTokens > _limits.MaxContext)
            throw new ArgumentException("Invalid prompt, worker count or context length.");
        bool training = request.Type == TaskType.Train;
        if (request.Stop is { } stop && (training || stop.Count is < 1 or > 4 ||
            stop.Any(x => x is not { Length: > 0 and <= 128 })))
            throw new ArgumentException("Supply one to four nonempty stop strings of at most 128 characters for inference.");
        if (request.SequencesPerStep < 1 || request.SequencesPerStep > _limits.MaxSequencesPerStep ||
            request.Precision is not ("auto" or "float32" or "bfloat16") ||
            !training && (request.DatasetBytes != 0 || request.SequencesPerStep != 1) ||
            training && (request.Epochs < 1 || request.Epochs > _limits.MaxTrainingSteps ||
                request.MaxTrainingSteps < request.Epochs || request.MaxTrainingSteps > _limits.MaxTrainingSteps ||
                request.AdapterRank < 1 || request.AdapterRank > _limits.MaxAdapterRank ||
                !double.IsFinite(request.LearningRate) || request.LearningRate is <= 0 or > 1) ||
            !training && (request.MaxNewTokens < 1 || request.MaxNewTokens > _limits.MaxNewTokens))
            throw new ArgumentException("Invalid token limit, adapter rank, epochs or learning rate.");

        int sequenceCount = 1;
        int inputBytes = Encoding.UTF8.GetByteCount(request.Prompt);
        if (request.JsonLines && request.DatasetBytes == 0)
        {
            try
            {
                int count = 0, longest = 0;
                foreach (string line in TrainingText.Inline(request.Prompt, true))
                {
                    if (++count > _limits.MaxInferenceSequences && !training)
                        throw new ArgumentException("Too many prompts in a single request.");
                    longest = Math.Max(longest, Encoding.UTF8.GetByteCount(line));
                }
                if (count == 0) throw new ArgumentException("The text is empty.");
                if (!training)
                {
                    sequenceCount = count;
                    inputBytes = longest;
                    if ((long)count * request.MaxNewTokens > _limits.MaxNewTokens)
                        throw new ArgumentException("The total requested tokens exceed the batch limit.");
                }
            }
            catch (InvalidDataException e) { throw new ArgumentException(e.Message); }
        }
        var model = await catalog.ResolveAsync(request.Model, request.Revision, ct);
        var config = model.Config;
        var shape = config.Shape;
        bool nativeBfloat16 = (config.Dtype ?? config.TorchDtype) == "bfloat16";
        if (!nativeBfloat16 && request.Precision == "bfloat16")
            throw new ArgumentException("BF16 execution requires BF16 source weights.");
        long baseBytes = checked((shape.BlockElements * shape.Layers +
            shape.EmbeddingElements * (shape.Tied ? 1 : 2) + shape.Width) * config.SourceWeightBytes);
        int weightBytes = request.Precision == "bfloat16" ||
            request.Precision == "auto" && nativeBfloat16 && baseBytes >= _limits.PreferNativeBfloat16MiB * 1048576L ? 2 : 4;
        int rank = training ? request.AdapterRank : 0;
        if (request.ResumeFromTaskId is { } previous)
        {
            var history = await store.CheckpointsAsync(previous, owner, ct);
            if (history.Length == 0 || history.Any(s => s.Count != history.Length || s.Results == null))
                throw new ArgumentException("A completed adapter training task from your account is required.");
            var saved = JsonSerializer.Deserialize<LanguageSpec>(history[0].Spec, LanguageStore.Json)!;
            if (saved.Job.Model.Repository != model.Repository || saved.Job.Model.Commit != model.Commit ||
                training && saved.Job.Workload.AdapterRank != rank)
                throw new ArgumentException("The adapter and base model revision or rank differ.");
            rank = saved.Job.Workload.AdapterRank;
            if (request.Precision == "auto") weightBytes = saved.Job.Workload.WeightBytes;
        }
        var context = request.ContextTokens == 0
            ? Math.Min(Math.Min(_limits.MaxContext, shape.Context),
                Math.Max(_limits.ChunkTokens, inputBytes + (training ? 1 : request.MaxNewTokens) + 4))
            : request.ContextTokens;
        // For inference MaxNewTokens is an upper bound. The leader stops each sequence at
        // its true context limit after tokenization, even when the request omitted a token cap.
        if (context > shape.Context || request.WorkerCount > shape.Layers)
            throw new ArgumentException("The model cannot support that context or layer count.");
        int chunk = Math.Min(Math.Min(context, _limits.ChunkTokens), (_limits.FrameBytes - 2048) / sizeof(float) / shape.Width);
        if (chunk <= 0) throw new ArgumentException("One activation exceeds the configured frame limit.");
        int concurrency = training ? Math.Min(request.SequencesPerStep, _limits.TrainingConcurrency)
            : Math.Min(sequenceCount, _limits.InferenceConcurrency);
        var work = new Workload(context, chunk, ConcurrentSequences: concurrency, AdapterRank: rank, WeightBytes: weightBytes,
            ReturnToEmbedding: shape.Tied, Frames: training ? request.Epochs : request.MaxNewTokens,
            SourceWeightBytes: config.SourceWeightBytes, InferenceOnly: !training && rank > 0,
            LeaderScratchBytes: TrainingText.ScratchBytes(request.DatasetBytes));
        var prefix = LanguageStageDto.CachePrefix(model.Repository, model.Commit);
        var profiles = await store.CandidatesAsync(owner, prefix, _limits.OfferLimit, _limits.MaxProfileAgeMinutes, ct);
        var offers = profiles.Select(p => ToOffer(p, prefix, shape.Layers))
            .Where(o => o.MemoryBytes > 0 && o.CacheLimitBytes > 0).ToList();
        var online = offers.Count;
        // Tokenization remains on the leader. This approximation affects ordering only, never admission or billing.
        var sourceBytes = request.DatasetBytes > 0 ? request.DatasetBytes : inputBytes;
        var inputTokens = (int)Math.Clamp((sourceBytes + 2L) / 3, 1, training ? int.MaxValue : context);
        var routing = new PlacementOptions(_limits.MaxWorkers, inputTokens, _limits.BandwidthWeight, _limits.LatencyWeight,
            routes.Any ? routes.Find : null, sequenceCount);
        PipelinePlacement? placement = null;
        if (online > 0 && request.WorkerCount <= online)
        {
            while (true)
            {
                try { placement = PipelinePlanner.Plan(shape, work, offers, request.WorkerCount, routing); break; }
                catch (InvalidOperationException)
                {
                    if (work.ConcurrentSequences == 1)
                    {
                        if (!nativeBfloat16 || work.WeightBytes == 2 || request.Precision != "auto" ||
                            request.ResumeFromTaskId.HasValue) break;
                        work = work with { WeightBytes = 2, ConcurrentSequences = concurrency };
                        continue;
                    }
                    // Smaller pipelines keep identical SGD batch semantics and use less activation memory.
                    work = work with { ConcurrentSequences = work.ConcurrentSequences - 1 };
                }
            }
        }
        var queued = placement == null;
        if (queued)
        {
            work = work with { ConcurrentSequences = 1 };
            int target = request.WorkerCount > 0 ? request.WorkerCount : Math.Min(_limits.MaxWorkers, shape.Layers);
            long capacity = _limits.FallbackWorkerMiB * 1048576L;
            var fallback = Enumerable.Range(0, target).Select(i =>
                new WorkerOffer($"queued-{i}", capacity, 8e9, 6.25e6, 0.05, false)).ToArray();
            placement = PipelinePlanner.Plan(shape, work, fallback, request.WorkerCount, routing with { ObservedLink = null });
        }
        var parts = placement!.Stages.ToArray();
        var stages = parts.Select((p, index) => new LanguageStageDto(model.Repository, model.Commit, index,
            parts.Length, p.Layers.Start, p.Layers.Count, shape.Layers, p.PeakBytes,
            PipelinePlanner.DiskBytes(shape, work, p.Layers), rank)).ToArray();
        var plan = new LanguagePlanDto(model.Repository, model.Commit, queued, online, context,
            stages.Sum(s => s.DiskBytes) - work.LeaderScratchBytes, stages, request.SequencesPerStep,
            work.ConcurrentSequences, chunk, work.LeaderScratchBytes, sequenceCount,
            work.WeightBytes == 2 ? "bfloat16" : "float32");
        var job = new ClusterJob(request.TaskId, model, work, parts.Select(p => p.Layers).ToArray(),
            training ? 0 : request.MaxNewTokens, training ? request.Epochs : 0, training ? request.LearningRate : 0,
            training ? request.MaxTrainingSteps ?? _limits.MaxTrainingSteps : _limits.MaxTrainingSteps,
            _limits.FrameBytes, request.ResumeFromTaskId.HasValue,
            request.SequencesPerStep, request.JsonLines, request.DatasetBytes, sequenceCount);
        return new(plan, job, parts.Select(p => Guid.TryParse(p.Worker, out var guid) ? guid : (Guid?)null).ToArray());
    }

    private static WorkerOffer ToOffer(WorkerProfile worker, string prefix, int layers)
    {
        LayerRange? cached = null;
        if (worker.Cached is { } key && key.StartsWith(prefix, StringComparison.Ordinal) &&
            key[prefix.Length..].Split('-') is [var first, var size] && int.TryParse(first, out var start) &&
            int.TryParse(size, out var count) && start >= 0 && count > 0 && count <= layers && start <= layers - count)
            cached = new LayerRange(start, count);
        return new WorkerOffer(worker.Id.ToString("N"), Math.Min(worker.MemoryLimit, (long)(worker.Ram * 0.8m)),
            Math.Clamp(worker.MemoryBandwidth ?? 8, 0.1, 10000) * 1e9,
            Math.Clamp(worker.Link ?? 20, 0.01, 100000) * 125000,
            Math.Clamp(worker.Latency ?? 50, 0, 10000) / 1000, false, cached,
            Math.Min(worker.CacheLimit, (long)(worker.Disk * 0.8m)));
    }
}
