using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace InfiniteGPU.Compute.Hub;

public sealed record PipelineFile(string Remote, string Name, long Bytes, string? Digest);
public sealed record PipelineBundle(string Repository, string Revision, string Tag, string Architecture,
    string License, IReadOnlyList<PipelineFile> Files)
{
    // The adapter revision is part of the capability advertised to the dispatcher.
    public const string Runtime = "transformers-5.27.1-r2";
    public const string PreviousRuntime = "transformers-5.27.1";
    public long Bytes => Files.Sum(f => f.Bytes);
    public long RequiredRam => checked((1536L << 20) + Bytes * 3 / 2);
    public string CacheKey => $"https://huggingface.co/{Repository}/tree/{Revision}#pipeline";
}

public sealed partial class HubClient
{
    // Never stage Hub code, plugins, pickles, custom kernel packages or arbitrary file names.
    private static readonly HashSet<string> Metadata = new(StringComparer.Ordinal)
    {
        "config.json", "processor_config.json", "preprocessor_config.json", "image_processor_config.json",
        "feature_extractor_config.json", "video_preprocessor_config.json", "generation_config.json",
        "tokenizer.json", "tokenizer_config.json", "special_tokens_map.json", "added_tokens.json",
        "vocab.txt", "vocab.json", "merges.txt", "tokenizer.model", "spiece.model", "sentencepiece.bpe.model",
        "chat_template.json", "chat_template.jinja", "model.safetensors.index.json", "normalizer.json",
        "sentencepiece.model", "tokenizer.model.v3", "bpe.codes", "vocab.bpe"
    };

    [GeneratedRegex(@"\Amodel(?:-\d{5}-of-\d{5})?\.safetensors\z", RegexOptions.CultureInvariant)]
    private static partial Regex WeightFile();

    public async Task<PipelineBundle> InspectAsync(string repository, string? revision, CancellationToken ct)
    {
        if (!HubRevision.ValidName(repository) || revision != null && !HubRevision.ValidCommit(revision))
            throw new ArgumentException("Expected a public owner/model and an optional full revision.");
        var metadata = new Uri($"https://huggingface.co/api/models/{repository}/revision/{revision ?? "main"}?blobs=true");
        using var doc = JsonDocument.Parse(await ReadFileAsync(metadata, 4 << 20, ct));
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
        var tag = Text(root, "pipeline_tag");
        root.TryGetProperty("cardData", out var card);
        var license = Text(card, "license");
        if (license is not ("apache-2.0" or "mit" or "bsd-3-clause" or "bsd-2-clause" or "isc" or
            "cc-by-4.0" or "cc0-1.0" or "unlicense" or "openrail" or "mpl-2.0" or "apache-2.0-with-llvm-exceptions"))
            throw new NotSupportedException("The license is missing or not enabled for public compute.");
        using var config = JsonDocument.Parse(await ReadFileAsync(
            new Uri($"https://huggingface.co/{repository}/resolve/{commit}/config.json"), 2 << 20, ct));
        var architecture = Text(config.RootElement, "model_type");
        if (architecture.Length is < 1 or > 90 || config.RootElement.TryGetProperty("quantization_config", out var quant)
            && quant.ValueKind != JsonValueKind.Null)
            throw new NotSupportedException("Choose a standard, unquantized Transformers checkpoint.");
        var sources = files.EnumerateArray().ToArray();
        var compat = architecture.StartsWith("qwen4", StringComparison.Ordinal) &&
            sources.Any(f => Text(f, "rfilename") == "tokenizer-compat/tokenizer.json");
        var selected = new List<PipelineFile>();
        foreach (var file in sources)
        {
            string remote = Text(file, "rfilename");
            bool tokenizer = compat && remote.StartsWith("tokenizer-compat/", StringComparison.Ordinal);
            var name = tokenizer ? remote["tokenizer-compat/".Length..] : remote;
            if (compat && !tokenizer && name is "tokenizer.json" or "tokenizer_config.json" or "merges.txt" or "vocab.json"
                    or "chat_template.jinja") continue;
            bool weight = WeightFile().IsMatch(name);
            if (!weight && !Metadata.Contains(name)) continue;
            if (weight && tokenizer || !file.TryGetProperty("size", out var length) ||
                !length.TryGetInt64(out var bytes) || bytes is < 1 or > (64L << 30) || !weight && bytes > (192L << 20))
                throw new NotSupportedException("Unexpected file size in the model manifest.");
            string? digest = file.TryGetProperty("lfs", out var lfs) ? Text(lfs, "sha256") : null;
            if (digest != null && (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit)))
                throw new InvalidDataException("Invalid Hub file digest.");
            selected.Add(new PipelineFile(remote, name, bytes, digest));
        }
        if (selected.Count > 512 || selected.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != selected.Count ||
            !selected.Any(f => WeightFile().IsMatch(f.Name)) || selected.All(f => f.Name != "config.json") ||
            selected.All(f => f.Name is not ("model.safetensors" or "model.safetensors.index.json")))
            throw new NotSupportedException("This runtime requires a public SafeTensors checkpoint and its configuration.");
        var bundle = new PipelineBundle(repository, commit, tag, architecture, license, selected);
        if (bundle.Bytes > 512L << 30) throw new NotSupportedException("Checkpoint exceeds the single-device limit.");
        return bundle;
    }

    /// <summary>Source and destination are both derived from a pinned, independently resolved allowlist.</summary>
    public async Task DownloadAsync(PipelineBundle bundle, PipelineFile file, string destination, CancellationToken ct)
    {
        if (!HubRevision.ValidName(bundle.Repository) || !HubRevision.ValidCommit(bundle.Revision) ||
            file.Remote != file.Name && file.Remote != "tokenizer-compat/" + file.Name ||
            !Metadata.Contains(file.Name) && !WeightFile().IsMatch(file.Name))
            throw new InvalidDataException("Bad model file.");
        var uri = new Uri($"https://huggingface.co/{bundle.Repository}/resolve/{bundle.Revision}/{file.Remote}");
        using var message = await OpenAsync(uri, null, ct);
        if (message.Content.Headers.ContentLength is long length && length != file.Bytes)
            throw new InvalidDataException("Model file size changed.");
        await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true);
        await using var stream = await message.Content.ReadAsStreamAsync(ct);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        byte[] chunk = new byte[131072];
        long received = 0;
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(60));
            var n = await stream.ReadAsync(chunk, idle.Token);
            if (n == 0) break;
            if ((received += n) > file.Bytes) throw new InvalidDataException("Unexpected model data.");
            digest.AppendData(chunk.AsSpan(0, n));
            await target.WriteAsync(chunk.AsMemory(0, n), ct);
        }
        if (received != file.Bytes || file.Digest != null &&
            !Convert.ToHexString(digest.GetHashAndReset()).Equals(file.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Incomplete or corrupt model file.");
    }
}
