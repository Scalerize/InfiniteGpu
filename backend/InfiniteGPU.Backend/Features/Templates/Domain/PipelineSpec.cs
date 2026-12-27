using InfiniteGPU.Backend.Features.Language.Domain;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Backend.Features.Templates.Domain;

internal sealed record TerminalDecoder(MediaDecoder Plan, string?[] Prompts);
internal sealed record OutputCodec(PipelineSpec Specification, PipelineStage[] Stages);

/// <summary>Server-only placement preferences. They are never serialized into the worker parameters.</summary>
internal record PipelineSpec(string RunMode, PipelineJob Pipeline, Guid?[]? Preferences = null)
{
    // Every consumer checks the entire chain, even at an ordinary endpoint.
    internal const string TensorPrefix = "{\"tensorSections\":true,";
    internal const string WaitingPrefix = "{\"awaitingCapacity\":true,";
    // The pinned runtime is present in plain, deferred and partitioned specs.
    internal const string ComponentMarker = "\"runtime\":\"" + Compute.Hub.PipelineBundle.ComponentRuntime + "\"";
    // Only the active, strict prediction interval requires a direct host.
    // The pinned component runtime already implies the tensor protocol.
    internal const string GuidancePrefix = "{\"guidanceRequired\":true,";
    [JsonPropertyOrder(-2), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool GuidanceRequired { get; init; }
    [JsonPropertyOrder(-3), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AwaitingCapacity { get; init; }
    [JsonPropertyOrder(-1), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TensorSections { get; init; }
    internal Guid? Preferred(int stage) =>
        Preferences != null && (uint)stage < Preferences.Length ? Preferences[stage] : null;
}
