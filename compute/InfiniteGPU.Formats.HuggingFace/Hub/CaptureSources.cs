using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    public static bool IsProgramFile(string? path) => RepositoryFiles.IsProgramFile(path);

    private static PipelineFile? CaptureSource(PublicRepository manifest)
    {
        var local = manifest.Files.Where(f => !f.Remote.Contains('/') && IsProgramFile(f.Remote)).ToArray();
        // Keep the canonical library save preferred. When only ambiguous variants
        // exist the caller must explicitly select a checkpoint.
        var canonical = local.SingleOrDefault(f => f.Remote == "model.safetensors")
            ?? local.SingleOrDefault(f => f.Remote == "model.safetensors.index.json");
        if (canonical != null) return canonical;
        return local.Length == 1 ? local[0] : null;
    }

    private async Task<PipelineFile[]> CaptureFilesAsync(HubLocation location, PublicRepository manifest,
        PipelineFile selection, HubReadPolicy policy, CancellationToken ct)
    {
        if (!IsProgramFile(selection.Remote)) throw new InvalidDataException("Invalid checkpoint selection.");
        if (GgufWeight(selection.Remote))
            return GgufFiles(manifest, location with { Checkpoint = selection.Remote }, policy);
        if (!selection.Remote.EndsWith(IndexSuffix, StringComparison.Ordinal)) return [selection];
        string extension = Path.GetExtension(selection.Remote[..^IndexSuffix.Length]);
        var candidates = manifest.Files.Where(f => IsRepositoryPath(f.Remote) &&
            f.Remote.EndsWith(extension, StringComparison.Ordinal)).ToArray();
        string selector = (location.Repository + "/" + location.Folder).TrimEnd('/');
        return await IndexedWeightsAsync(selector, manifest, candidates, selection, policy, ct);
    }
}
