using InfiniteGPU.Backend.Features.Language.Domain;

namespace InfiniteGPU.Backend.Features.Templates.Domain;

internal sealed record TerminalDecoder(MediaDecoder Plan, string?[] Prompts);
internal sealed record OutputCodec(PipelineSpec Specification, PipelineStage[] Stages);

/// <summary>Server-only placement preferences. They are never serialized into the worker parameters.</summary>
internal sealed record PipelineSpec(string RunMode, PipelineJob Pipeline, Guid?[]? Preferences = null)
{
    internal Guid? Preferred(int stage) =>
        Preferences != null && (uint)stage < Preferences.Length ? Preferences[stage] : null;
}
