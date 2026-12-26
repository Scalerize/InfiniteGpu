using System.Text.Json;

namespace InfiniteGPU.Compute.Hub;

public sealed record HubGraph(string Repository, string Revision, string License, string File, long Bytes, string? Digest)
{
    // Keep the already downloaded manifest only on the importing PC. A small named
    // tensor can occupy a slice of a file much larger than the inline upload limit.
    internal IReadOnlyList<PipelineFile> Sources { get; init; } = [];

    public bool WeightFilesExceed(IEnumerable<string> locations, long limit)
    {
        string folder = File[..(File.LastIndexOf('/') + 1)];
        var names = locations.Select(name => folder + name).ToHashSet(StringComparer.Ordinal);
        foreach (var source in Sources)
            if (names.Contains(source.Remote) && (limit -= source.Bytes) < 0) return true;
        return false;
    }
}

public sealed partial class HubClient
{
    private sealed record PublicRepository(string Revision, string Tag, string License, IReadOnlyList<PipelineFile> Files);

    private static PublicRepository Subdirectory(PublicRepository manifest, string folder)
    {
        var entries = manifest.Files.Where(f => f.Remote.StartsWith(folder, StringComparison.Ordinal) &&
                f.Remote.Length > folder.Length && IsRepositoryPath(f.Remote))
            .Select(f => f with { Name = f.Remote[folder.Length..], Remote = f.Remote[folder.Length..] }).ToArray();
        if (entries.Length == 0) throw new NotSupportedException("The selected checkpoint folder is empty.");
        return manifest with { Files = entries };
    }

    private async Task<PublicRepository> ReadRepositoryAsync(string repository, string? revision, HubReadPolicy policy,
        CancellationToken ct)
    {
        if (!HubRevision.ValidName(repository) || revision != null && !HubRevision.ValidCommit(revision))
            throw new ArgumentException("Expected a public owner/model and an optional full revision.");
        var metadata = new Uri($"https://huggingface.co/api/models/{repository}/revision/{revision ?? "main"}?blobs=true");
        using var doc = JsonDocument.Parse(await ReadFileAsync(metadata, policy.MaxMetadataBytes, ct));
        var root = doc.RootElement;
        static string Text(JsonElement element, string property) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var item) &&
            item.ValueKind == JsonValueKind.String ? item.GetString()! : "";
        var commit = Text(root, "sha");
        if (!HubRevision.ValidCommit(commit) || revision != null && !commit.Equals(revision, StringComparison.OrdinalIgnoreCase) ||
            !root.TryGetProperty("siblings", out var files) || files.ValueKind != JsonValueKind.Array ||
            root.TryGetProperty("private", out var priv) && priv.ValueKind == JsonValueKind.True ||
            root.TryGetProperty("gated", out var gated) && gated.ValueKind is not (JsonValueKind.False or JsonValueKind.Null))
            throw new NotSupportedException("Only public, ungated repositories with an immutable revision are supported.");
        root.TryGetProperty("cardData", out var card);
        var license = Text(card, "license");
        var entries = new List<PipelineFile>();
        foreach (var file in files.EnumerateArray())
        {
            var name = Text(file, "rfilename");
            if (name.Length == 0 || !file.TryGetProperty("size", out var length) ||
                !length.TryGetInt64(out long bytes) || bytes < 1) continue;
            string? digest = file.TryGetProperty("lfs", out var lfs) ? Text(lfs, "sha256") : null;
            if (digest != null && (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit)))
                throw new InvalidDataException("Invalid Hub file digest.");
            entries.Add(new(name, name, bytes, digest));
        }
        return new(commit, Text(root, "pipeline_tag"), license, entries);
    }

    /// <summary>Repository paths are remote identifiers only. No path supplied by a model is opened locally.</summary>
    internal static bool IsRepositoryPath(string name) =>
        name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '-' or '_') &&
        name.Split('/').All(component => component is not ("" or "." or ".."));

    public async Task<HubGraph> DownloadGraphAsync(string repository, string? revision, string? graph,
        string destination, long maxBytes, CancellationToken ct, HubReadPolicy? policy = null)
    {
        if (graph != null && (!IsRepositoryPath(graph) || !graph.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Expected a relative ONNX path within this model.");
        var manifest = await ReadRepositoryAsync(repository, revision, policy ?? new(), ct);
        var options = manifest.Files.Where(f => IsRepositoryPath(f.Remote) &&
            f.Remote.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)).ToArray();
        var file = graph != null ? options.SingleOrDefault(f => f.Remote == graph) :
            options.SingleOrDefault(f => f.Remote == "model.onnx") ??
            options.SingleOrDefault(f => f.Remote == "onnx/model.onnx") ??
            (options.Length == 1 ? options[0] : null);
        if (file == null) throw new NotSupportedException("Choose the ONNX export path in this model.");
        if (file.Bytes > maxBytes) throw new InvalidDataException("This ONNX export exceeds the configured model size.");
        var bundle = new PipelineBundle(repository, manifest.Revision, manifest.Tag, "onnx", manifest.License, [file]);
        await DownloadShardAsync(bundle, file, destination, ct);
        return new(repository, manifest.Revision, manifest.License, file.Remote, file.Bytes, file.Digest)
            { Sources = manifest.Files };
    }
}
