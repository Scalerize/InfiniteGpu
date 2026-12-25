using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Contracts.Models;

/// <summary>Fields are ordered in the UI and addressed by name on the wire.</summary>
public sealed record ModelField(string Name, string Kind, string? Format = null, bool Optional = false,
    long? MaxBytes = null, string? DataType = null, long[]? Shape = null, JsonElement? Fixed = null);

public sealed record ModelSignature(string Source, string Model, ModelField[] Inputs, ModelField[] Outputs,
    string? Revision = null, string? Pipeline = null, long ModelBytes = 0, string? License = null,
    string? Architecture = null, string? Runtime = null, bool Distributed = false);

[JsonConverter(typeof(JsonStringEnumConverter<RunTarget>))]
public enum RunTarget { Network, Mixed, Personal }

public sealed record TemplateDefinition(string Source, string Model, ModelField[] Inputs, ModelField[] Outputs,
    string? Revision = null, string? Pipeline = null, int MaxNewTokens = 128, int ContextTokens = 0,
    int WorkerCount = 0, string Precision = "auto", TaskResourceRequirementsDto? Resources = null,
    PartitioningOptionsDto? Partitioning = null, int MaxItems = 1, decimal? MaxCostUsd = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] RunTarget Target = RunTarget.Network);

public sealed record ModelRun(Dictionary<string, JsonElement>? Inputs = null,
    Dictionary<string, JsonElement>[]? Items = null, int? Version = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("max_cost_usd")] decimal? MaxCostUsd = null, string? QuoteId = null);

public sealed record PipelineJob(string Model, string Revision, string Pipeline, long ModelBytes,
    ModelField[] Inputs, ModelField[] Outputs, int MaxNewTokens, string Runtime, PipelineRuntimeLimits? Limits = null)
{
    /// <summary>Optional pinned header bytes on the worker assignment only. Discarded before execution.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, byte[]>? CheckpointHeaders { get; init; }
}

/// <summary>Contiguous blocks in execution order. Each worker materializes only its own interval.</summary>
public sealed record PipelineStage(int First, int Count, long MemoryBytes, long DownloadBytes, long MatrixWorkspaceBytes = 0)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long StreamFromBytes { get; init; }
}
public sealed record PipelineActivation(string FileUrl, string Sha256, long Bytes);
/// <summary>Position within a single input's independent windows. The terminal stage restores item order.</summary>
public sealed record PipelineWindow(int Item, int Items, int Index, int Count);

public sealed record PipelinePartition(PipelineStage[] Stages, int Index = 0, PipelineActivation? Input = null,
    int MaxWindows = 1, PipelineWindow? Window = null, PipelineActivation[]? Join = null)
{
    public static string OutputName(int part, int count) =>
        count == 1 ? "activation" : FormattableString.Invariant($"activation{part}");
}
public sealed record PipelinePassage(int Item, int Items, int First, int Count);
public sealed record PipelineParameters(PipelineJob Pipeline, Dictionary<string, JsonElement> Inputs,
    PipelinePartition? Partition = null, PipelinePassage? Passage = null, PipelineActivation[]? Assembly = null, long MatrixWorkspaceBytes = 0)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long StreamFromBytes { get; init; }
}
