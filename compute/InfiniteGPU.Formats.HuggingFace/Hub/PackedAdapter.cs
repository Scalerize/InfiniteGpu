using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    // A data-only adapter has no authority to choose its base, paths, scaling
    // mode or execution backend. Validate the assignment again on worker replay.
    private async Task<PipelineBundle> InspectAdapterAsync(string repository, HubLocation location,
        PublicRepository manifest, HubReadPolicy policy, PipelineAdapter adapter, CancellationToken ct)
    {
        var (selector, pin) = adapter.Pin();
        if (location.Checkpoint != null && location.Checkpoint != adapter.File || !IsProgramFile(adapter.File))
            throw new InvalidDataException("This adapter file differs from the selected checkpoint.");
        var file = manifest.Files.SingleOrDefault(f => f.Remote == adapter.File) ??
            throw new InvalidDataException("The selected adapter file is absent from this revision.");
        int end = file.Remote.LastIndexOf('/') + 1;
        if (manifest.Files.Any(f => f.Remote == file.Remote[..end] + "adapter_config.json"))
            throw new NotSupportedException("Use the supplied PEFT configuration for this adapter.");

        var basis = ComponentLocation(selector);
        if (policy.CheckpointHeaders != null && policy.PinnedComponents?.ContainsKey(selector) != true)
            throw new InvalidDataException("A video adapter must receive its assigned base revision.");
        var supplied = policy.SelectedComponents ?? (policy.CheckpointHeaders == null ? null : policy.PinnedComponents);
        policy = ComponentSelection.Apply(policy, supplied);
        if (policy.CheckpointHeaders != null && ComponentSource.BaseRevision(policy, basis.Repository, selector) != pin[^40..])
            throw new InvalidDataException("The adapter base has changed since inspection.");
        var checkpoint = new ComponentCheckpoint("adapter", new ComponentState("", LowRankProjection.Store));
        var part = checkpoint.Part(file, 0, 1);
        var address = location.Resolve(manifest.Revision, file.Remote);
        var header = await ReadStateHeaderAsync(address, file.Bytes, policy, 0, ct);
        var tensors = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
        SafeTensorArchive.ParseHeader(tensors, part.Name, header, file.Bytes);
        var weights = tensors.Values.ToArray();
        // Check the factor syntax, ranks and scale policy before reading the
        // base. The selected graph decides which matrices are actually used.
        _ = LowRankFactors.Read(weights, "", adapter.Scaling, adapter.Alpha);
        long bytes = header.LongLength + sizeof(long);
        try
        {
            if (adapter.BasisFile != null)
                return await InspectAdapterCheckpointAsync(repository, manifest, part, weights, bytes, policy, adapter, ct);
            return await BindVideoSourceAsync(repository, manifest, [part], tensors, ProjectionEncoding.Dense,
                bytes, policy, ct, preloaded: new Dictionary<string, byte[]> { [part.Name] = header });
        }
        catch (ModelLoadException ex) when (ex.Failure == ModelLoadFailure.NeedsBase &&
            ex.Alternatives is { Components.Length: > 0 } nested && nested.Repository == basis.Repository)
        {
            throw AdapterDependencyFailure(repository, manifest, basis, adapter, ex);
        }
    }
}
