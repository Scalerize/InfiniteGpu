using System.Text.Json.Serialization;
namespace InfiniteGPU.Contracts.Models;

/// <summary>Public repositories are pinned to an immutable commit before the first assignment.</summary>
public sealed record LanguageTaskRequest
{
    public Guid TaskId { get; init; }
    public string? Name { get; init; }
    public required string Model { get; init; }
    public string? Revision { get; init; }
    public string Precision { get; init; } = "auto";
    public required string Prompt { get; init; }
    public TaskType Type { get; init; } = TaskType.Inference;
    public int WorkerCount { get; init; }
    public int MaxNewTokens { get; init; } = 1;
    public IReadOnlyList<string>? Stop { get; init; }
    public int ContextTokens { get; init; }
    public int Epochs { get; init; } = 1;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxTrainingSteps { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QuoteId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MaxCostUsd { get; init; }
    public int SequencesPerStep { get; init; } = 1;
    public bool JsonLines { get; init; }
    public string? DatasetUrl { get; init; }
    public string? DatasetSha256 { get; init; }
    public long DatasetBytes { get; init; }
    public int AdapterRank { get; init; } = 4;
    public double LearningRate { get; init; } = 0.01;
    public Guid? ResumeFromTaskId { get; init; }
}

public sealed record LanguagePlanDto(string Model, string Revision, bool Queued, int WorkersOnline, int ContextTokens,
    long TotalModelBytes, IReadOnlyList<LanguageStageDto> Stages, int SequencesPerStep = 1, int ConcurrentSequences = 1,
    int ChunkTokens = 0, long ScratchBytes = 0, int SequenceCount = 1, string Precision = "float32");
public sealed record LanguageTensorDto(int FirstHead, int Heads, int FirstKeyValueHead, int KeyValueHeads,
    int FirstNeuron, int Neurons, int FirstToken, int TokenCount, int MinimumProtocol,
    string ProjectionReduction = "sum", string? GradientReduction = null);
public sealed record LanguageStageDto(string Model, string Revision, int Index, int Count, int FirstLayer,
    int LayerCount, int TotalLayers, long PeakBytes, long DiskBytes, int AdapterRank)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LanguageTensorDto? Tensor { get; init; }

    public static string CacheRoot(string model, string revision) =>
        $"https://huggingface.co/{model}/tree/{revision}#";
    public static string CachePrefix(string model, string revision) => CacheRoot(model, revision) + "layers-";
    public static string CacheKey(string model, string revision, int start, int count) =>
        $"{CachePrefix(model, revision)}{start}-{count}";
    public const string TensorMarker = "#tensor-";
    // Two numbers describe whole layers on a modern worker. Partial layers
    // have a role and four or six interval coordinates instead.
    public static string TensorLayerKey(string model, string revision, int start, int count) =>
        FormattableString.Invariant($"{CacheRoot(model, revision)}tensor-{start}-{count}");
    public static string TensorKey(string model, string revision, bool leader, int firstHead, int heads,
        int firstNeuron, int neurons, int firstToken = 0, int tokenCount = 0)
    {
        string prefix = FormattableString.Invariant(
            $"{CacheRoot(model, revision)}tensor-{(leader ? 1 : 0)}-{firstHead}-{heads}-{firstNeuron}-{neurons}");
        return tokenCount == 0 ? prefix : FormattableString.Invariant($"{prefix}-{firstToken}-{tokenCount}");
    }
}
public sealed record LanguageProgressDto(string Phase, int Completed, int Total, int Version,
    double? Loss, double? GradientNorm, string? Text);
public sealed record LanguageTicketRequest(Guid SubtaskId, Guid LeaseId);
public sealed record LanguageTicketDto(string Ticket, DateTime ExpiresUtc)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int AdditionalTransferSeconds { get; init; }
}
