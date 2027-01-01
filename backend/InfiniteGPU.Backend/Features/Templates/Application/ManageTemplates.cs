using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using InfiniteGPU.Backend.Features.Inference.Application;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal sealed record EditTemplate(string Name, TemplateDefinition Definition, Guid? KeyId = null, int Revision = 0)
{
    internal TemplateKind Kind { get; init; }
}
internal sealed record PublishTemplate(int Revision, Guid? KeyId = null, int? Version = null);
internal sealed record TemplateSummaryDto(Guid Id, string Name, TemplateState State, Guid? KeyId, int Revision, int? PublishedVersion,
        int LatestVersion, DateTime UpdatedAtUtc, long Runs, Guid? LegacyTaskId);
internal sealed record TemplateListDto(IEnumerable<TemplateSummaryDto> Items, int? Next);
internal sealed record TemplateDetailsDto(TemplateSummaryDto Template, int Version, TemplateDefinition Definition);
internal sealed record TemplateEditedDto(Guid Id, int Revision, int Version);
internal sealed record TemplateChangedDto(Guid Id, int Revision, TemplateState State);

internal interface ITemplateAdministration
{
    Task<TemplateListDto> ListAsync(string owner, int offset, CancellationToken ct);
    Task<TemplateDetailsDto> ReadAsync(string owner, Guid id, int? version, CancellationToken ct);
    Task<TemplateEditedDto> SaveAsync(string user, Guid? id, EditTemplate request, CancellationToken ct);
    Task<TemplateChangedDto> ChangeAsync(string user, Guid id, PublishTemplate request, TemplateState state, CancellationToken ct);
}

// Source blobs are create-only and scoped to their owner. Keep only the inspected size,
// never placement preferences, and never compete for the space reserved for accepted quotes.
internal sealed class OnnxWorkloadCache(IOptions<QuoteSettings> settings) : IDisposable
{
    private readonly MemoryCache _entries = new(new MemoryCacheOptions { SizeLimit = settings.Value.Capacity });
    private readonly TimeSpan _lifetime = TimeSpan.FromMinutes(settings.Value.LifetimeMinutes);

    internal bool TryGet(string owner, string model, out long bytes) =>
        _entries.TryGetValue<long>((owner, model), out bytes);

    internal void Remember(string owner, string model, long bytes) =>
        _entries.Set((owner, model), bytes, new MemoryCacheEntryOptions().SetSize(1).SetSlidingExpiration(_lifetime));

    public void Dispose() => _entries.Dispose();
}

internal sealed class ManageTemplates(ITemplateAdministration admin, ModelInspector inspector, ModelInputs inputs,
    ITaskResourceEstimator resources, OnnxWorkloadCache workloads,
    IOptions<InferenceOptions> inference, IOptions<PipelineLimits> pipelines, IOptions<Language.Domain.LanguageOptions> language)
{
    internal async ValueTask<long> OnnxWorkloadAsync(string owner, TemplateDefinition definition, CancellationToken ct)
    {
        // WorkloadRamBytes is server-only and absent when reading any published JSON revision,
        // including imported templates. Never infer it from the requester's placement minimum.
        if (definition.Resources is { WorkloadRamBytes: > 0 } inspected) return inspected.WorkloadRamBytes;
        if (workloads.TryGet(owner, definition.Model, out var bytes)) return bytes;
        var estimate = await resources.EstimateAsync(owner, TaskType.Inference, [definition.Model], null, ct);
        workloads.Remember(owner, definition.Model, estimate.WorkloadRamBytes);
        return estimate.WorkloadRamBytes;
    }

    internal async Task<TemplateDefinition> ValidateAsync(string owner, TemplateDefinition definition, CancellationToken ct, bool studio = false)
    {
        if (definition == null || !Enum.IsDefined(definition.Target) || definition.MaxItems < 1 || definition.MaxCostUsd is <= 0 or > 100000 ||
            definition.Source is not ("onnx" or "language" or "pipeline" or "huggingface") ||
            definition.Adapter != null && !definition.Adapter.IsValid() ||
            definition.MaxNewTokens < 1 || definition.WorkerCount < 0 ||
            definition.ContextTokens is < 0 or > 16777216 || definition.Precision is not ("auto" or "float32" or "bfloat16"))
            throw new AdmissionException(422, "Invalid model, budget or generation limits.");
        ModelInspector.ValidateFields(definition.Inputs, definition.Outputs, definition.Source == "onnx");
        if (definition.Source == "onnx" && (definition.ToolPolicy != null || definition.AllowTools))
            throw new AdmissionException(422, "Tools require a supported chat model.");
        if (definition.Inputs.Any(i => i.EncodedImage) &&
            (definition.Resources?.KernelProfile is not { CpuOnly: true } profile || (profile.Types & (1 << 2)) == 0))
            throw new AdmissionException(422, "An encoded image input requires an inspected CPU graph with a uint8 port.");
        if (definition.Partitioning is { Guidance: not GuidancePreference.Serial } candidate &&
            (!candidate.Enabled || candidate.TensorParallel || !Enum.IsDefined(candidate.Guidance) ||
                definition.Source is "onnx" or "language"))
            throw new AdmissionException(422, "Two-worker guidance requires native pipeline partitioning.");
        if (definition.Source == "onnx")
        {
            var policy = inference.Value;
            if (definition.Adapter != null || definition.ComponentPins != null ||
                definition.MaxItems > policy.MaxItems || !ArtifactReference.TryParse(definition.Model, out var file) || file.FileType != TaskUploadFileType.Model ||
                file.InputName != "model" || !file.FileExtension.Equals("onnx", StringComparison.OrdinalIgnoreCase) ||
                definition.Partitioning is { TensorParallel: true } tp && !tp.CanSplitTensor(policy.MaxStages, policy.MaxStageRuns) ||
                definition.Inputs.Any(i => i.Optional && !i.Fixed.HasValue) || definition.Partitioning is { Enabled: true } p &&
                    (p.TargetStageMemoryBytes < 0 || p.RequestedStageCount < 0 || p.RequestedStageCount > policy.MaxStages ||
                     p.MicroBatchCount < 1 || p.MicroBatchCount > policy.MaxMicroBatches ||
                     (long)p.RequestedStageCount * p.MicroBatchCount > policy.MaxStageRuns ||
                     p.WarmReplicaCount is < 0 or > 16 || definition.MaxItems != 1) ||
                definition.Resources is { } r && (r.KernelProfile?.IsValid() == false ||
                    r.RamBytes is < 0 or > (1L << 42) || r.DiskBytes is < 0 or > (1L << 43) ||
                    r.MinimumComputeTops is < 0 or > 1000000 || r.MinimumNetworkMbps is < 0 or > 100000))
                throw new AdmissionException(422, "Invalid ONNX model, resource limits or partitioning.");
            var estimate = await resources.EstimateAsync(owner, TaskType.Inference,
                [definition.Model], definition.Resources, ct);
            return inputs.ValidatePresets(definition with { Resources = estimate });
        }

        var signature = await inspector.InspectAsync(owner, new InspectModel(definition.Model, definition.Revision,
            definition.Pipeline, definition.Source, Studio: studio, ComponentPins: definition.ComponentPins, Adapter: definition.Adapter), ct);
        if (definition.Partitioning is { Guidance: not GuidancePreference.Serial } && !signature.SupportsGuidancePair)
            throw new AdmissionException(422, "The selected operation does not support two-worker guidance.");
        if (definition.ToolPolicy != null || definition.AllowTools)
        {
            if (!signature.SupportsTools || definition.Inputs.All(f => f.Name != "prompt" || f.Fixed.HasValue))
                throw new AdmissionException(422, "Tools require a supported chat model with an editable prompt.");
            if (definition.ToolPolicy != null) ToolConversation.Validate(definition.ToolPolicy);
        }
        if (definition.Inputs.Length != signature.Inputs.Length || signature.Inputs.Any(f =>
            !definition.Inputs.Any(x => x.Name == f.Name && x.Kind == f.Kind)) ||
            definition.Outputs.Length != signature.Outputs.Length || signature.Outputs.Any(f =>
                !definition.Outputs.Any(x => x.Name == f.Name && x.Kind == f.Kind)) ||
            (signature.Source == "language"
                ? definition.MaxItems > language.Value.MaxInferenceSequences || definition.WorkerCount > language.Value.MaxWorkers ||
                  definition.ContextTokens > language.Value.MaxContext || definition.MaxNewTokens > language.Value.MaxNewTokens
                : definition.MaxItems > pipelines.Value.MaxItems || definition.WorkerCount > pipelines.Value.MaxStages ||
                  definition.Partitioning is { Enabled: true } partition &&
                      (partition.RequestedStageCount < 0 || partition.RequestedStageCount > pipelines.Value.MaxStages ||
                       partition.TargetStageMemoryBytes < 0 || partition.MicroBatchCount < 1 ||
                       partition.MicroBatchCount > pipelines.Value.MaxStageRuns) ||
                  definition.MaxNewTokens > pipelines.Value.MaxNewTokens))
            throw new AdmissionException(422, "These inputs or placement settings do not match the inspected model.");
        return inputs.ValidatePresets(definition with
        {
            Source = signature.Source, Pipeline = signature.Pipeline, Revision = signature.Revision, Resources = null,
            ComponentPins = signature.ComponentPins, Adapter = signature.Adapter,
            Partitioning = signature.Source == "pipeline" && definition.Partitioning is { Enabled: true }
                ? definition.Partitioning : null, Outputs = signature.Outputs,
            Inputs = signature.Inputs.Select(f => f with
                { Fixed = definition.Inputs.Single(i => i.Name == f.Name).Fixed }).ToArray()
        });
    }

    internal async Task<TemplateEditedDto> EditAsync(string user, Guid? id, EditTemplate request, CancellationToken ct)
    {
        if (request.Name?.Trim() is not { Length: > 0 and <= 128 } name || name.Any(char.IsControl) ||
            id != null && request.Revision is < 1 or int.MaxValue) throw new AdmissionException(400, "Invalid name or revision.");
        if (request.Kind == TemplateKind.Studio && (request.KeyId != null ||
            string.Equals(request.Definition?.Pipeline?.Trim(), "any-to-any", StringComparison.OrdinalIgnoreCase)))
            throw new AdmissionException(422, "Studio does not support API keys or Any-to-Any models.");
        if (request.Kind == TemplateKind.Api && request.Definition?.ToolPolicy != null)
            throw new AdmissionException(422, "Set allowTools on the template. The caller supplies functions with each run.");
        if (request.Kind == TemplateKind.Studio && request.Definition?.AllowTools == true)
            throw new AdmissionException(422, "Select the tools available in this studio.");
        var definition = await ValidateAsync(user, request.Definition!, ct, request.Kind == TemplateKind.Studio);
        if (request.Kind == TemplateKind.Studio && definition.Pipeline == "any-to-any")
            throw new AdmissionException(422, "Any-to-Any models are unavailable in Studio.");
        if (definition.Source == "onnx")
            workloads.Remember(user, definition.Model, definition.Resources!.WorkloadRamBytes);
        return await admin.SaveAsync(user, id, request with { Name = name, Definition = definition }, ct);
    }
}
