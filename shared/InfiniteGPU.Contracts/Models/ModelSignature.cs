using System.Text.Json;

namespace InfiniteGPU.Contracts.Models;

/// <summary>Fields are ordered in the UI and addressed by name on the wire.</summary>
public sealed record ModelField(string Name, string Kind, string? Format = null, bool Optional = false,
    long? MaxBytes = null, string? DataType = null, long[]? Shape = null, JsonElement? Fixed = null);

public sealed record ModelSignature(string Source, string Model, ModelField[] Inputs, ModelField[] Outputs,
    string? Revision = null, string? Pipeline = null, long ModelBytes = 0, string? License = null,
    string? Architecture = null, string? Runtime = null, bool Distributed = false);

public sealed record TemplateDefinition(string Source, string Model, ModelField[] Inputs, ModelField[] Outputs,
    string? Revision = null, string? Pipeline = null, int MaxNewTokens = 128, int ContextTokens = 0,
    int WorkerCount = 0, string Precision = "auto", TaskResourceRequirementsDto? Resources = null,
    PartitioningOptionsDto? Partitioning = null, int MaxItems = 1, decimal? MaxCostUsd = null);

public sealed record ModelRun(Dictionary<string, JsonElement>? Inputs = null,
    Dictionary<string, JsonElement>[]? Items = null, int? Version = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("max_cost_usd")] decimal? MaxCostUsd = null, string? QuoteId = null);

public sealed record PipelineJob(string Model, string Revision, string Pipeline, long ModelBytes,
    ModelField[] Inputs, ModelField[] Outputs, int MaxNewTokens, string Runtime, PipelineRuntimeLimits? Limits = null);

public sealed record PipelineParameters(PipelineJob Pipeline, Dictionary<string, JsonElement> Inputs);
