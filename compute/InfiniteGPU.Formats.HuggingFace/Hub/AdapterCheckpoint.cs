using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    // Resolve the explicitly chosen checkpoint through its ordinary importer.
    // The child has no adapter of its own. Preserve its physical row sources
    // and canonical program, then bind the combined graph a second time without
    // re-reading the checkpoint or borrowing its cache identity.
    private async Task<PipelineBundle> InspectAdapterCheckpointAsync(string repository, PublicRepository manifest,
        PipelineFile part, WeightSlice[] factors, long directoryBytes, HubReadPolicy policy, PipelineAdapter adapter,
        CancellationToken ct)
    {
        var (selector, pin) = adapter.Pin();
        string selected = selector + "/" + adapter.BasisFile;
        var location = HubLocation.Parse(selected);
        if (location.Checkpoint != adapter.BasisFile ||
            location.Repository.Equals(HubLocation.Parse(repository).Repository, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A video adapter must select an independent checkpoint.");
        long remaining = policy.MaxMetadataBytes - directoryBytes;
        if (remaining < 1) throw new InvalidDataException("Component directories exceed the metadata limit.");
        var request = ForLibrary(policy, selector) with { Adapter = null, MaxMetadataBytes = checked((int)remaining) };
        var source = await InspectAsync(selected, pin[^40..], ct, request);
        if (!source.ComponentProgram || !DiffusionArchitecture.SupportsAdapter(source.Architecture) ||
            source.Index is not { } tensors || source.Network?.Denoising == null ||
            tensors.Any(t => LowRankProjection.IsFactor(t.Name)) ||
            source.Files.SingleOrDefault(f => f.IsDescription && f.Name == "model_index.json")?.Content is not { } description ||
            source.Revision != pin[^40..])
            throw new NotSupportedException("The selected checkpoint needs a complete, unadapted video program.");

        var files = new List<PipelineFile> { part };
        foreach (var file in source.Files)
        {
            if (file.Embedded || file.Component != null || file.Content != null)
            {
                files.Add(file);
                continue;
            }
            string remote = location.Folder + file.Remote;
            files.Add(file with { Remote = remote, Component = new(location.Repository, source.Revision, remote),
                ComponentVocabulary = !IsWeight(file) });
        }
        ValidateFiles(files, policy);
        var index = JsonElement.Parse(description, DescriptionOptions);
        var model = new PipelineBundle(repository, manifest.Revision, source.Tag, source.Architecture, manifest.License, files)
        {
            ComponentPins = new Dictionary<string, string>(StringComparer.Ordinal) { [selector] = pin },
            RequiresComponentRuntime = true, Adapter = adapter, SentencePiece = source.SentencePiece,
            VocabularyOrigin = source.VocabularyOrigin
        };
        var combined = AttachVideoPins(model, source.ComponentPins, policy);
        WeightSlice[] weights = [.. part.Checkpoint!.Bind(factors), .. tensors];
        _ = LowRankProjection.Bind(weights, adapter);
        return await DescribeDiffusionAsync(combined, index, policy, ct, weights);
    }

    private static ModelLoadException AdapterDependencyFailure(string repository, PublicRepository manifest,
        HubLocation basis, PipelineAdapter adapter, ModelLoadException failure)
    {
        var nested = failure.Alternatives!;
        var (key, pin) = adapter.Pin();
        if (nested.Repository != basis.Repository || nested.Revision != pin[^40..])
            throw new InvalidDataException("The component choices do not belong to the selected base.");
        var roles = nested.Components!;
        var pins = new Dictionary<string, string>(nested.ComponentPins ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        pins.Add(key, pin);
        var alternatives = new ModelAlternatives(HubLocation.Parse(repository).Repository, manifest.Revision, [], [], [], false)
        {
            Components = [new("adapter_basis", "DiffusionPipeline", [key]), .. roles],
            ComponentPins = pins
        };
        return new(ModelLoadFailure.NeedsBase, failure.Message, alternatives, failure);
    }
}
