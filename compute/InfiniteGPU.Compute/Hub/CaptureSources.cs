using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private const string IndexSuffix = ".index.json";

    private static bool GgufWeight(string file) => file.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);

    private static bool CaptureWeight(string file) =>
        file.EndsWith(".safetensors", StringComparison.Ordinal) || IsConverted(file) || GgufWeight(file) ||
        file.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".pt", StringComparison.OrdinalIgnoreCase) ||
        file.EndsWith(".pth", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase);

    public static bool IsProgramFile(string? path)
    {
        if (path is not { Length: > 0 and <= 384 } || !IsRepositoryPath(path)) return false;
        if (GgufWeight(path))
            return !HubReference.IsNumberedWeight(path) || GgufVolumeName.IsFirst(Path.GetFileName(path));
        if (path.EndsWith(IndexSuffix, StringComparison.Ordinal))
            return !GgufWeight(path[..^IndexSuffix.Length]) && CaptureWeight(path[..^IndexSuffix.Length]);
        return CaptureWeight(path) && !HubReference.IsNumberedWeight(path);
    }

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
