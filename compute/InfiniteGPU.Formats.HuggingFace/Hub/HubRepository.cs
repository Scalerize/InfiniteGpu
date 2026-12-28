using System.Text.Json;

namespace InfiniteGPU.Compute.Hub;

public sealed record HubGraph(string Repository, string Revision, string License, string File, long Bytes, string? Digest)
{
    public bool Captured { get; init; }
    public string[]? WeightOrigins { get; init; }
    public static bool ValidOrigins(bool captured, string[]? origins) => origins == null ||
        captured && origins is { Length: > 0 and <= 8 } &&
        origins.Distinct(StringComparer.Ordinal).Count() == origins.Length &&
        origins.All(reference => reference is { Length: > 0 and <= 768 } && ComponentSource.Weight(reference) != null);

    internal static string OriginPath(int i) => FormattableString.Invariant($"infinitegpu-adapters/{i:00000}.safetensors");
    internal static string CapturedFile(string digest) => $"capture-{digest}.onnx";
    public static bool IsCapture(string file, string? digest) =>
        digest is { Length: 64 } && digest.All(char.IsAsciiHexDigit) && HubClient.IsGraphPath(file) &&
        file[(file.LastIndexOf('/') + 1)..] == CapturedFile(digest);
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
    private sealed record PublicRepository(string Revision, string Tag, string License, IReadOnlyList<PipelineFile> Files)
    {
        internal string[] BaseModels { get; init; } = [];
        internal string? ComponentBase { get; init; }
        internal bool IsAdapter { get; init; }
    }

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
        if (policy.IncludeAlternatives && (root.TryGetProperty("private", out var hidden) && hidden.ValueKind == JsonValueKind.True ||
            root.TryGetProperty("gated", out var restricted) && restricted.ValueKind is not (JsonValueKind.False or JsonValueKind.Null)))
            throw new ModelLoadException(ModelLoadFailure.AccessRequired,
                "This model requires access. Use a local export that you are allowed to share.", null);
        if (!HubRevision.ValidCommit(commit) || revision != null && !commit.Equals(revision, StringComparison.OrdinalIgnoreCase) ||
            !root.TryGetProperty("siblings", out var files) || files.ValueKind != JsonValueKind.Array ||
            root.TryGetProperty("private", out var priv) && priv.ValueKind == JsonValueKind.True ||
            root.TryGetProperty("gated", out var gated) && gated.ValueKind is not (JsonValueKind.False or JsonValueKind.Null))
            throw new NotSupportedException("Only public, ungated repositories with an immutable revision are supported.");
        root.TryGetProperty("cardData", out var card);
        var license = Text(card, "license");
        var entries = new List<PipelineFile>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files.EnumerateArray())
        {
            var name = Text(file, "rfilename");
            if (name.Length == 0 || !file.TryGetProperty("size", out var length) ||
                !length.TryGetInt64(out long bytes) || bytes < 1) continue;
            if (!names.Add(name)) throw new InvalidDataException("A Hub file appears more than once.");
            string? digest = file.TryGetProperty("lfs", out var lfs) ? Text(lfs, "sha256") : null;
            if (digest != null && (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit)))
                throw new InvalidDataException("Invalid Hub file digest.");
            entries.Add(new(name, name, bytes, digest));
        }
        var bases = ReadBases(card);
        bool single = bases.Length == 1 && card.TryGetProperty("base_model", out var declaration) &&
            (declaration.ValueKind == JsonValueKind.String ||
                declaration.ValueKind == JsonValueKind.Array && declaration.GetArrayLength() == 1);
        return new(commit, Text(root, "pipeline_tag"), license, entries)
        {
            BaseModels = policy.IncludeAlternatives ? bases : [],
            ComponentBase = single ? bases[0] : null,
            IsAdapter = policy.IncludeAlternatives && (Text(root, "library_name") == "peft" ||
                root.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array &&
                tags.EnumerateArray().Any(IsAdapterTag))
        };
    }

    /// <summary>Repository paths are remote identifiers only. No path supplied by a model is opened locally.</summary>
    internal static bool IsRepositoryPath(string name) => InfiniteGPU.Contracts.Models.HubReference.Relative(name);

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
