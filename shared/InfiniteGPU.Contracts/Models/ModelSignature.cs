using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Contracts.Models;

/// <summary>Fields are ordered in the UI and addressed by name on the wire.</summary>
public sealed record ModelField(string Name, string Kind, string? Format = null, bool Optional = false,
    long? MaxBytes = null, string? DataType = null, long[]? Shape = null, JsonElement? Fixed = null)
{
    // Display hint only. The original signed graph controls tensor decoding.
    [JsonPropertyName("encodedImage"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EncodedImage { get; init; }
}

public sealed record ModelSignature(string Source, string Model, ModelField[] Inputs, ModelField[] Outputs,
    string? Revision = null, string? Pipeline = null, long ModelBytes = 0, string? License = null,
    string? Architecture = null, string? Runtime = null, bool Distributed = false)
{
    // Alternative signatures refer to the same pinned revision. Do not copy
    // these choices to a template or an execution assignment.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ModelOperation[]? Operations { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsGuidancePair { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsTools { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PipelineAdapter? Adapter { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? ComponentPins { get; init; }
}

public sealed record ModelOperation(string Source, string Pipeline, ModelField[] Inputs, ModelField[] Outputs,
    string Runtime, bool Distributed)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsTools { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsGuidancePair { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<RunTarget>))]
public enum RunTarget { Network, Mixed, Personal }

public sealed record TemplateDefinition(string Source, string Model, ModelField[] Inputs, ModelField[] Outputs,
    string? Revision = null, string? Pipeline = null, int MaxNewTokens = 128, int ContextTokens = 0,
    int WorkerCount = 0, string Precision = "auto", TaskResourceRequirementsDto? Resources = null,
    PartitioningOptionsDto? Partitioning = null, int MaxItems = 1, decimal? MaxCostUsd = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] RunTarget Target = RunTarget.Network)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolPolicy? ToolPolicy { get; init; }
    // API templates carry permission only. Tools and connections belong to the requester.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowTools { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PipelineAdapter? Adapter { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? ComponentPins { get; init; }
}

public sealed record ModelRun(Dictionary<string, JsonElement>? Inputs = null,
    Dictionary<string, JsonElement>[]? Items = null, int? Version = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("max_cost_usd")] decimal? MaxCostUsd = null, string? QuoteId = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? EnabledTools { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolDefinition[]? Tools { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolResponse? ToolResponse { get; init; }
}

public sealed record PipelineJob(string Model, string Revision, string Pipeline, long ModelBytes,
    ModelField[] Inputs, ModelField[] Outputs, int MaxNewTokens, string Runtime, PipelineRuntimeLimits? Limits = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExtendedStreaming { get; init; }
    [JsonIgnore]
    public PipelineAdapter? Adapter => Limits?.Adapter;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? ComponentPins { get; init; }

    /// <summary>Optional pinned header bytes on the worker assignment only. Discarded before execution.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, byte[]>? CheckpointHeaders { get; init; }
}

/// <summary>Contiguous blocks in execution order. Each worker materializes only its own interval.</summary>
public sealed record PipelineStage(int First, int Count, long MemoryBytes, long DownloadBytes, long MatrixWorkspaceBytes = 0)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PipelineTensor? Tensor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PipelineGuidance? Guidance { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long StreamFromBytes { get; init; }
}
public sealed record PipelineTensor(bool Attention, int First, int Count, int Total)
{
    [JsonIgnore] public bool Starts => First == 0;
    [JsonIgnore] public bool Ends => (long)First + Count == Total;
}
public sealed record PipelineActivation(string FileUrl, string Sha256, long Bytes);
/// <summary>Position within a single input's independent windows. The terminal stage restores item order.</summary>
public sealed record PipelineWindow(int Item, int Items, int Index, int Count);

public sealed record PipelinePartition(PipelineStage[] Stages, int Index = 0, PipelineActivation? Input = null,
    int MaxWindows = 1, PipelineWindow? Window = null, PipelineActivation[]? Join = null)
{
    public static string OutputName(int part, int count) =>
        count == 1 ? "activation" : FormattableString.Invariant($"activation{part}");

    /// <summary>Validate the complete chain before materializing any stage. A subdivided
    /// block advances the checkpoint cursor once, after all heads and all FFN channels.</summary>
    public int ValidateStages()
    {
        if (Stages == null || (uint)Index >= Stages.Length)
            throw new InvalidDataException("Invalid pipeline stage index.");
        int cursor = 0;
        PipelineTensor? previous = null;
        for (int i = 0; i < Stages.Length; ++i)
        {
            var stage = Stages[i];
            if (stage == null || stage.First != cursor || stage.Count < 1)
                throw new InvalidDataException("Invalid stage order.");
            if (stage.Guidance is { } pair)
            {
                if (i == 0 || i == Stages.Length - 1 || stage.Tensor != null || stage.Count != 1 ||
                    pair.Block != stage.First || MaxWindows != 1 || Window != null || Join != null)
                    throw new InvalidDataException("A paired stage requires one independent denoising block.");
                pair.Validate(Array.MaxLength);
            }
            if (stage.Tensor is not { } slice)
            {
                if (previous != null) throw new InvalidDataException("Incomplete tensor block.");
                cursor = checked(cursor + stage.Count);
                continue;
            }
            if (i == 0 || i == Stages.Length - 1 || stage.Count != 1 || slice.First < 0 ||
                slice.Count <= 0 || (long)slice.First + slice.Count > slice.Total)
                throw new InvalidDataException("Invalid tensor stage.");
            bool valid = previous switch
            {
                null => slice.Attention && slice.Starts,
                { Ends: true } => !slice.Attention && slice.Starts,
                _ => slice.Attention == previous.Attention && slice.Total == previous.Total &&
                    slice.First == previous.First + previous.Count
            };
            if (!valid) throw new InvalidDataException("Missing, overlapping or out-of-order tensor interval.");
            if (!slice.Attention && slice.Ends)
            {
                cursor = checked(cursor + 1);
                previous = null;
            }
            else previous = slice;
        }
        return cursor;
    }
}
public sealed record PipelinePassage(int Item, int Items, int First, int Count);
public sealed record PipelineParameters(PipelineJob Pipeline, Dictionary<string, JsonElement> Inputs,
    PipelinePartition? Partition = null, PipelinePassage? Passage = null, PipelineActivation[]? Assembly = null, long MatrixWorkspaceBytes = 0)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long StreamFromBytes { get; init; }
    [JsonPropertyOrder(-4), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GuidanceSeat? GuidanceSeat { get; init; }

    // Keep every later phase and its pinned weights. Only the current,
    // not-yet-started optional pair can fall back to one worker.
    public PipelineParameters SerialGuidance()
    {
        if (Partition is not { } partition || GuidanceSeat is { Negative: true } ||
            (uint)partition.Index >= (uint)partition.Stages.Length ||
            partition.Stages[partition.Index].Guidance is not { Required: false })
            throw new InvalidDataException("This assignment does not allow serial guidance.");
        var stages = partition.Stages.ToArray();
        stages[partition.Index] = stages[partition.Index] with { Guidance = null };
        return this with { GuidanceSeat = null, Partition = partition with { Stages = stages } };
    }
}
