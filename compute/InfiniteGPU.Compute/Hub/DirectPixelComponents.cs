using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private async Task<PipelineBundle> InspectDirectPixelsAsync(string repository, PublicRepository manifest,
        EmbeddedState delta, HubReadPolicy policy, CancellationToken ct)
    {
        if (delta.Description != null || delta.Quantized || delta.Lossless != null || policy.Adapter != null)
            throw new InvalidDataException("A direct decoder must identify exactly one projection layout.");
        var overlay = new DirectPixelOverlay(delta.Header, delta.Weights);
        ComponentRequirement[] requirements =
        [
            new("video_base", "MiniMaxH3ModularPipeline", ["MiniMaxAI/MiniMax-H3"]) { AllowCompatibleSource = true },
            new("denoiser", "Ref2VAPruned", ["Comfy-Org/MiniMax-H3"])
        ];
        // Both components must be explicitly selected. A similarly shaped
        // text-only or unpruned model is not interchangeable with this base.
        var selected = await ResolveComponentsAsync(repository, manifest, requirements, policy, ct, requireSelection: true);
        var library = selected.Resolved["video_base"];
        var denoiser = selected.Resolved["denoiser"];
        var origin = denoiser.Source.Files.SingleOrDefault(f => f.Remote == DirectPixelOverlay.Denoiser) ??
            throw ComponentFailure(repository, manifest, selected, "Select a revision with the declared pruned denoiser.");
        var model = new PipelineBundle(repository, manifest.Revision, manifest.Tag, DiffusionArchitecture.Packed,
            manifest.License, []) { ComponentPins = selected.Pins };
        var file = denoiser.Origin(origin);
        var basis = await ReadEmbeddedStateAsync(Address(model, file), file, policy, delta.MetadataBytes, ct);
        if (basis.Encoding != ProjectionEncoding.Dense || basis.Lossless != null || basis.Quantized)
            throw new InvalidDataException("The selected readout requires the declared dense base.");
        var bottom = overlay.Basis(basis.Weights, delta.Weights).Part(file, 0, 2);
        var top = overlay.Delta().Part(delta.File, 1, 2);
        long remaining = policy.MaxMetadataBytes - delta.MetadataBytes - basis.MetadataBytes;
        if (remaining < 1) throw new InvalidDataException("Component directories exceed the metadata limit.");
        var parts = new VideoSources(this, model, policy with { MaxMetadataBytes = checked((int)remaining) });
        parts.Files.Add(bottom);
        parts.Files.Add(top);
        await LoadVideoLibraryAsync(repository, manifest, selected, library, parts, policy, ct, direct: true);
        return await BindComponentsAsync(model with { Files = parts.Files }, (files, tensors) =>
        {
            _ = LowRankProjection.Bind(tensors, null, directPixels: true);
            return PackedVideoDefinition.Describe(files, parts.Descriptions, basis.Weights,
                ProjectionEncoding.Int8, overlay);
        }, parts.Directories, policy, ct, preloaded: new Dictionary<string, byte[]>
        {
            [bottom.Name] = basis.Header, [top.Name] = delta.Header
        });
    }
}
