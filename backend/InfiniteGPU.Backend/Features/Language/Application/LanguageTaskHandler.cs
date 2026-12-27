using System.Text;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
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

public sealed partial class LanguageTaskHandler(AppDbContext db, LanguageStore store, ModelCatalog catalog, DispatchWakeup wakeup,
    TaskArtifactStorage storage, RecentRoutes routes,
    IOptions<LanguageOptions> options, ILogger<LanguageTaskHandler> logger)
{
    private readonly LanguageOptions _limits = options.Value;

    [LoggerMessage(4706, LogLevel.Information, "Created model task {TaskId} for {Stages} workers. Queued {Queued}, reserved bytes {Memory}")]
    private static partial void ModelTaskCreated(ILogger logger, Guid taskId, int stages, bool queued, long memory);

    public Task<LanguagePlanDto> PreviewAsync(LanguageTaskRequest request, string owner, CancellationToken ct) =>
        PreviewAsync(request, owner, null, ct);

    internal async Task<LanguagePlanDto> PreviewAsync(LanguageTaskRequest request, string owner, PipelineDecoder? pipeline,
        CancellationToken ct)
    {
        if (await TaskAccounts.ActiveBalance(db, owner, ct) == null) throw new UnauthorizedAccessException();
        return (await PrepareAsync(request, owner, pipeline, ct)).Plan;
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
        var pricedBody = JsonSerializer.SerializeToUtf8Bytes(request with { QuoteId = null }, LanguageStore.Json);
        var fingerprint = System.Security.Cryptography.SHA256.HashData(pricedBody);
        return (await AdmitAsync(request, owner, Convert.ToHexString(fingerprint), ct, pricedBody: pricedBody)).Job;
    }

    internal async Task<(TaskDto Job, bool Replayed)> AdmitAsync(LanguageTaskRequest request, string owner,
        string? submissionSha256, CancellationToken ct, PipelineDecoder? pipeline = null, byte[]? pricedBody = null)
    {
        if (request.TaskId == Guid.Empty) throw new ArgumentException("Task ID is required.");
        var account = await TaskAccounts.Submission(db, owner, request.TaskId, ct) ?? throw new UnauthorizedAccessException();
        if (account.ExistingDigest != null)
        {
            var accepted = ReplayDigest(account.ExistingDigest);
            var existing = await store.FindAsync(request.TaskId, owner, ct) ?? throw new LanguageReplayConflict();
            return (Replay(request, existing, accepted), true);
        }
        if (!store.Personal && account.Balance <= 0) throw new InsufficientFundsException();
        var prepared = await PrepareAsync(request, owner, pipeline, ct);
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
            var job = await store.InsertAsync(owner, request, prepared, ct, submissionSha256, pipeline);
            wakeup.Signal();
            ModelTaskCreated(logger, job.Id, prepared.Job.Layers.Length, prepared.Plan.Queued, job.RequiredRamBytes);
            var result = TaskHub.BuildTaskDto(job);
            result.ModelUrl = job.OnnxModelBlobUri!;
            return (result, false);
        }
        catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 })
        {
            db.ChangeTracker.Clear();
            if (await store.FindAsync(request.TaskId, owner, ct) is { } found)
                return (Replay(request, found, ReplayDigest(found.SubmissionSha256)), true);
            throw new LanguageReplayConflict();
        }

        string? ReplayDigest(string? stored)
        {
            if (stored == submissionSha256 || stored == "" && submissionSha256 == null) return submissionSha256;
            if (pricedBody != null && MaximumCostIdentity.MatchesOtherScale(stored, pricedBody, "maxCostUsd"u8))
                return stored;
            throw new LanguageReplayConflict();
        }
    }

    private TaskDto Replay(LanguageTaskRequest request, SavedTask saved, string? submissionSha256)
    {
        if (saved.Personal != store.Personal || saved.Mixed != store.Mixed || saved.SubmissionSha256 != submissionSha256 ||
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
            EstimatedCost = saved.EstimatedCost, CreatedAt = saved.CreatedAt, Status = saved.Status,
            SubtasksCount = saved.Count, Personal = saved.Personal, Mixed = saved.Mixed };
    }

    private async Task<WorkerOffer[]> OffersAsync(HubRevision model, string owner, decimal? hourly, bool training, CancellationToken ct)
    {
        var prefix = LanguageStageDto.CacheRoot(model.Repository, model.Commit);
        var profiles = await store.CandidatesAsync(owner, prefix, _limits.OfferLimit, _limits.MaxProfileAgeMinutes, ct,
            hourly, training: training);
        return profiles.Select(p => p.ToOffer(prefix, model.Config.NumHiddenLayers))
            .Where(o => o.MemoryBytes > 0 && o.CacheLimitBytes > 0).ToArray();
    }

    private PlacementOptions Routing(int tokens, int sequences) =>
        new(_limits.MaxWorkers, tokens, _limits.BandwidthWeight, _limits.LatencyWeight,
            routes.Any ? routes.Find : null, sequences, _limits.PlacementSearchSteps);

    internal async Task<Func<decimal, long, MediaDecoder?>> PrepareMediaAsync(Guid task, string owner,
        decimal hourly, MediaBudget budget, CancellationToken ct, RunTarget? target = null)
    {
        var prefix = LanguageStageDto.CacheRoot(budget.Model.Repository, budget.Model.Commit);
        var profiles = await store.CandidatesAsync(owner, prefix, int.MaxValue, _limits.MaxProfileAgeMinutes, ct, hourly, target);
        var routing = Routing(budget.PromptTokens, budget.DecoderSequences);
        // The encoder and the decoder share a single rate. Reuse this language
        // snapshot if either side changes the peak of the proposed pipeline.
        return (rate, ceiling) =>
        {
            var eligible = WorkerProfile.Window(profiles.Where(p => p.MinimumHourly <= rate), _limits.OfferLimit);
            var offers = eligible.Select(p => p.ToOffer(prefix, budget.Model.Config.NumHiddenLayers))
                .Where(o => o.MemoryBytes > 0 && o.CacheLimitBytes > 0).ToArray();
            var sized = ceiling > 0 && (budget.TargetMemory <= 0 || ceiling < budget.TargetMemory)
                ? budget with { TargetMemory = ceiling } : budget;
            return MediaDecoder.Place(task, sized, _limits, offers, routing, routes.Any ? routes.Direct : null, ct);
        };
    }

    private async Task<PreparedJob> PrepareAsync(LanguageTaskRequest request, string owner, PipelineDecoder? pipeline,
        CancellationToken ct)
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
        var model = pipeline?.Model ?? await catalog.ResolveAsync(request.Model, request.Revision, ct);
        if (pipeline != null && (training || request.Model != model.Repository || request.Revision != model.Commit))
            throw new InvalidDataException("The selected decoder no longer matches the pipeline.");
        var config = model.Config;
        var shape = config.Shape;
        bool nativeBfloat16 = DecoderWorkload.NativeBfloat16(config);
        int weightBytes = DecoderWorkload.Precision(config, request.Precision, _limits);
        int rank = training ? request.AdapterRank : 0;
        bool spoolAdapter = false;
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
            spoolAdapter = AdapterStorage.NeedsSpool(history, saved.Job.TensorParallel);
            if (request.Precision == "auto") weightBytes = saved.Job.Workload.WeightBytes;
        }
        var context = request.ContextTokens == 0
            ? Math.Min(Math.Min(_limits.MaxContext, shape.Context),
                Math.Max(_limits.ChunkTokens, inputBytes + (training ? 1 : request.MaxNewTokens) + 4))
            : request.ContextTokens;
        // For inference MaxNewTokens is an upper bound. The leader stops each sequence at
        // its true context limit after tokenization, even when the request omitted a token cap.
        if (context > shape.Context || request.WorkerCount > shape.Layers &&
            (!model.HasTensorRanges || request.WorkerCount > TensorSlice.MaximumRanks(shape)))
            throw new ArgumentException("The model cannot support that context or layer count.");
        int concurrency = training ? Math.Min(request.SequencesPerStep, _limits.TrainingConcurrency)
            : Math.Min(sequenceCount, _limits.InferenceConcurrency);
        var work = DecoderWorkload.Create(model, _limits, context, concurrency, weightBytes,
            training ? request.Epochs : request.MaxNewTokens, rank, training, TrainingText.ScratchBytes(request.DatasetBytes));
        if (spoolAdapter) work = work with { SpoolAdapter = true };
        bool requireTensor = request.WorkerCount > shape.Layers;
        if (requireTensor)
        {
            if (!TensorTraining.Supports(shape, work))
                throw new ArgumentException("This training objective cannot be split across attention heads.");
            work = work with { MatrixWorkspaceBytes = 0, ConcurrentSequences = training ? 1 : work.ConcurrentSequences };
        }
        var offers = await OffersAsync(model, owner, null, training, ct);
        int online = DecoderPlacement.Online(shape, work, offers, requireTensor, model.RequiresZip64Reader);
        // Tokenization remains on the leader. This approximation affects ordering only, never admission or billing.
        var sourceBytes = request.DatasetBytes > 0 ? request.DatasetBytes : inputBytes;
        var inputTokens = (int)Math.Clamp((sourceBytes + 2L) / 3, 1, training ? int.MaxValue : context);
        var routing = Routing(inputTokens, sequenceCount);
        bool allowBfloat16 = nativeBfloat16 && request.Precision == "auto" && request.ResumeFromTaskId == null;
        var fit = DecoderPlacement.Fit(model, work, offers, request.WorkerCount, routing, allowBfloat16,
            _limits, routes.Any ? routes.Direct : null, ct, pipeline?.Preference);
        bool queued = fit.Placement == null;
        // Keep the accepted request separate from the current cut. A worker can leave or
        // change its budget between this preview and the atomic grant of the entire cohort.
        var deferred = new DeferredPlacement(inputTokens, allowBfloat16, request.WorkerCount, queued,
            !queued && fit.Workload != work ? work : null) { Preference = pipeline?.Preference };
        if (!queued) work = fit.Workload;
        var parts = fit.Placement?.Stages.ToArray() ??
            PipelinePlanner.WaitingStages(shape, work, offers, Math.Max(1, request.WorkerCount), _limits.MaxWorkers);
        var stages = LanguageStages.Describe(model, work, parts, offers);
        var plan = new LanguagePlanDto(model.Repository, model.Commit, queued, online, context,
            parts.Sum(p => PipelinePlanner.StoredBytes(shape, work, p.Layers)), stages, request.SequencesPerStep,
            work.ConcurrentSequences, work.ChunkTokens,
            checked(work.LeaderScratchBytes + parts.Sum(p => checked(PipelinePlanner.AttentionFileBytes(shape, work, p.Layers)
                + PipelinePlanner.AdapterSpoolBytes(shape, work, p.Layers)))), sequenceCount,
            work.WeightBytes == 2 ? "bfloat16" : "float32");
        var job = new ClusterJob(request.TaskId, model, work, parts.Select(p => p.Layers).ToArray(),
            training ? 0 : request.MaxNewTokens, training ? request.Epochs : 0, training ? request.LearningRate : 0,
            training ? request.MaxTrainingSteps ?? _limits.MaxTrainingSteps : _limits.MaxTrainingSteps,
            _limits.FrameBytes, request.ResumeFromTaskId.HasValue,
            request.SequencesPerStep, request.JsonLines, request.DatasetBytes, sequenceCount);
        return new(plan, job, WorkerProfile.Preferred(parts), deferred);
    }
}
