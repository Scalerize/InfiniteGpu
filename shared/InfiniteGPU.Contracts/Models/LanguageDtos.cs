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
public sealed record LanguageStageDto(string Model, string Revision, int Index, int Count, int FirstLayer,
    int LayerCount, int TotalLayers, long PeakBytes, long DiskBytes, int AdapterRank)
{
    public static string CachePrefix(string model, string revision) =>
        $"https://huggingface.co/{model}/tree/{revision}#layers-";
    public static string CacheKey(string model, string revision, int start, int count) =>
        $"{CachePrefix(model, revision)}{start}-{count}";
}
public sealed record LanguageProgressDto(string Phase, int Completed, int Total, int Version,
    double? Loss, double? GradientNorm, string? Text);
public sealed record LanguageTicketRequest(Guid SubtaskId, Guid LeaseId);
public sealed record LanguageTicketDto(string Ticket, DateTime ExpiresUtc);
