using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Compute.Cluster;

public sealed record ClusterJob(Guid TaskId, HubRevision Model, Workload Workload, LayerRange[] Layers,
    int MaxNewTokens, int Epochs, double LearningRate, int MaxTrainingSteps, int FrameLimit, bool Resume = false,
    int SequencesPerStep = 1, bool JsonLines = false, long DatasetBytes = 0, int SequenceCount = 1)
{
    // An encoder may emit several independent acoustic windows for one input item.
    // The final text still has one row per item, in the original order.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int SourceWindows { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ExplicitLanguageWindows { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? SourceRowsByWindow { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? WindowsByItem { get; init; }
    [JsonIgnore] public int DecoderSequences => SourceWindows == 0 ? SequenceCount : SourceWindows;

    // The full prefix may be processed again exactly once for each sequence.
    // The broker and every follower must enforce the same physical limits.
    public ContextReplay MaximumReplay()
    {
        if (Epochs > 0 || MaxNewTokens < 2) return default;
        var shape = Model.Config.Shape;
        return ContextReplay.For(shape, Workload, ContextReplay.Boundary(shape, Workload), MaxNewTokens);
    }

    public SourceTransfer Source() => SourceTransfer.For(Model.Config.CrossAttention, Workload.ChunkTokens,
        SourceWindows, ExplicitLanguageWindows, SourceRowsByWindow);
    public long SourceCalls() => Source().Calls;
    public long SourcePositions() => Source().Positions;

    public long MaximumFrameBytes()
    {
        var shape = Model.Config.Shape;
        long row = TensorParallel
            ? DecoderPayload.TensorRowBytes(shape, Workload.LeaderMediaFileBytes > 0, Workload.ContextTokens)
            : DecoderPayload.MaximumRowBytes(shape, Workload.LeaderMediaFileBytes > 0);
        long tile = TensorParallel && Workload.Training ? TensorTraining.TileBytes(shape, Workload.AdapterRank) : 0;
        return checked(DecoderPayload.FrameOverhead + Math.Max(tile, Workload.ChunkTokens * row));
    }

    // Text shares its item budget across all windows. A terminating EOS occupies a
    // prediction slot without consuming a visible token in the shared budget.
    public int MaximumOutputSteps() => Model.Config.CrossAttention?.VariableRows == true
        ? checked((MaxNewTokens - 1) * SequenceCount + DecoderSequences)
        : checked(MaxNewTokens * DecoderSequences);

    public long MaximumGenerationPositions() =>
        checked((Workload.ContextTokens + (long)MaximumReplay().Positions) * DecoderSequences);

    public long MaximumGenerationCalls()
    {
        var source = Source();
        return checked(source.Calls + source.ExtraCalls + DecoderSequences *
            (1L + (Workload.ContextTokens - 1L) / Workload.ChunkTokens + MaxNewTokens + MaximumReplay().Calls));
    }

    [JsonIgnore] public bool TensorParallel => Layers is [{ Slice: not null }, ..];

    public long MaximumPeerCalls() => TensorParallel && Layers.Length > 1
        ? MaximumPeerCalls(Layers[1]) // Only a suffix of the group can have no attention.
        : checked(MaximumGenerationCalls() * (Model.Config.Latent?.Loop is { } loop ? Layers.Max(loop.Visits) : 1));

    public long MaximumPeerCalls(LayerRange layer) => layer.Slice is { Index: > 0 } rank
        ? Workload.Training ? MaximumTrainingCalls(rank, MaxTrainingSteps) : TensorCalls.MaximumFollower(this, rank)
        : checked(MaximumGenerationCalls() * (Model.Config.Latent?.Loop?.Visits(layer) ?? 1));

    public long MaximumTrainingCalls(TensorSlice rank, int steps) =>
        TensorTraining.Calls(Model.Config.Shape, Workload, rank, (long)steps * SequencesPerStep, steps);

    /// <summary>Checked independently before the broker assigns a stage and before the worker fetches its data.</summary>
    public void ValidatePurpose(bool estimate = false)
    {
        if (Workload == null || Workload.TrainingOnly && (Epochs <= 0 || MaxNewTokens != 0))
            throw new InvalidDataException("The job does not match the reserved training mode.");
        Workload.ValidateMode();
        TensorSlice.ValidateGroup(Model.Config.Shape, Workload, Layers);
        if (TensorParallel && (!Model.HasTensorRanges || MaximumFrameBytes() > FrameLimit ||
            (Workload.Training ? !Workload.TrainingOnly || Epochs > MaxTrainingSteps || SequencesPerStep < 1 ||
                !double.IsFinite(LearningRate) || LearningRate is <= 0 or > 1 :
                Epochs != 0 || MaxNewTokens < 1 || Resume != (Workload.AdapterRank > 0) || Resume && !Workload.InferenceOnly)))
            throw new InvalidDataException("This job cannot execute a tensor group.");
        if (Model.Config.Delta?.Streams != null && MaximumFrameBytes() > FrameLimit)
            throw new InvalidDataException("A decoder chunk exceeds the negotiated frame size.");
        if ((uint)ExplicitLanguageWindows > (uint)SourceWindows)
            throw new InvalidDataException("Invalid language selection count.");
        ValidateSourceWindows(estimate);
        if (Model.Config.CrossAttention != null
            ? SourceWindows < SequenceCount || SequenceCount < 1 || Epochs != 0 ||
                Workload.LeaderMediaFileBytes <= 0 || Workload.ConcurrentSequences != 1
            : SourceWindows != 0)
            throw new InvalidDataException("Unexpected encoder window count.");
        if (Workload.SliceWeightRows && !Model.HasNativeRows)
            throw new InvalidDataException("Raw matrix rows are unavailable for this checkpoint.");
    }

    private void ValidateSourceWindows(bool estimate)
    {
        if (Model.Config.CrossAttention is not { VariableRows: true } source)
        {
            if (SourceRowsByWindow != null || WindowsByItem != null)
                throw new InvalidDataException("Unexpected variable source layout.");
            return;
        }
        if (estimate && ExplicitLanguageWindows == 0 && WindowsByItem == null && SourceRowsByWindow == null) return;
        if (ExplicitLanguageWindows != 0 || WindowsByItem?.Length != SequenceCount ||
            SourceRowsByWindow?.Length != SourceWindows || SourceWindows < SequenceCount)
            throw new InvalidDataException("Missing encoder window lengths.");
        int offset = 0;
        foreach (int count in WindowsByItem)
        {
            if (count < 1 || count > SourceWindows - offset) throw new InvalidDataException("Invalid source windows.");
            _ = SourceLayout.OutputTokens(MaxNewTokens, count);
            for (int i = 0; i < count; ++i)
            {
                int rows = SourceRowsByWindow[offset++];
                if (rows < (count == 1 ? 1 : 2) || rows > source.SourceRows ||
                    i + 1 < count && rows != source.SourceRows)
                    throw new InvalidDataException("Unexpected text window shape.");
            }
        }
        if (offset != SourceWindows) throw new InvalidDataException("Unassigned encoder windows.");
    }
}

public sealed record DatasetSource(string Url, string Sha256);
public sealed record WorkerAssignment(ClusterJob Job, int Index, Guid SubtaskId, string? Prompt,
    int StartupSeconds, int WorkSeconds, int IdleSeconds, IReadOnlyList<string>? Stop = null)
{
    /// <summary>Disk reserved for this rank including its prompt, tokenizer, history and reloadable groups.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? StorageLimitBytes { get; init; }

    /// <summary>Only data links can wait for reloads during a forward pass.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int WeightReadSeconds { get; init; }

    [JsonIgnore] public int LinkSeconds => Math.Max(IdleSeconds, WeightReadSeconds);

    public StageDefinition Definition => new(Job.Model.Config, Job.Workload, Job.Layers[Index]);
}
public sealed record WorkerReady(long AssignedBytes, long DownloadedBytes, int Tensors, long WorkingSet, int ProcessId,
    int InitialVersion, int TotalSteps)
{
    // Leader only. Older workers omit this count. No token IDs are sent to the broker.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long InputPositions { get; init; }
}
public sealed record ClusterProgress(string Phase, int Completed, int Total, int Version,
    double? Loss = null, double? GradientNorm = null, string? Text = null);
public sealed record GenerationUsage(int PromptTokens, int[] GeneratedTokens, string[] FinishReasons,
    int[]? PromptTokensBySequence = null, int?[]? EndTokenIds = null);
public sealed record ProjectionUsage(long ForwardCalls, long BackwardCalls, long MatrixBytes, long ReservedBytes, bool Recovered);
public sealed record WorkerResult(int Index, int Version, long DurationTicks, int Calls, long SentBytes, long ReceivedBytes,
    int TokenCount, string? Text, double? InitialLoss, double? Loss, string? AdapterSha256, long AdapterBytes, int DirectLinks,
    LinkSample[]? Paths = null, GenerationUsage? Usage = null, ProjectionUsage? DirectX = null)
{
    public byte[]? AdapterLayerHashes { get; init; }
    // A disk-constrained stage may need to load the same tensor several times.
    // These are cumulative network bytes for diagnostics, never a pricing input.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? CumulativeWeightBytes { get; init; }
}
public sealed record UploadTarget(string UploadUri, string Reference);
public sealed record PeerIdentity(string Ticket, Uri Api);
public sealed record PeerHello(int Protocol, int Index, Guid TaskId, bool Direct);
public sealed record TrainingCheckpointSource(int Version, IReadOnlyList<CheckpointPart> Parts);
public sealed record CheckpointPart(string Url, string Sha256, int Start, int Count)
{
    /// <summary>SHA-256 per requested logical layer, ordered by layer index. Older snapshots
    /// retain just the whole-file hash and use the bounded streaming reader.</summary>
    public byte[]? LayerHashes { get; init; }
}
public static class ClusterProtocol
{
    public const int Version = 1;
    public const string Header = "X-InfiniteGPU-Ticket";
    public const string Session = "/api/tasks/language/session";
    public const string Link = "/api/tasks/language/link/";
    public const string ActivationLink = Link + "activation";
    public const int ControlBytes = 2 * 1024 * 1024;
    public const int ReportBytes = 96 * 1024;
}
