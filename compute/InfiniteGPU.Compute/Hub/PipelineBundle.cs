using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed record HubReadPolicy(int MaxHeaderBytes = 32 << 20, int MaxMetadataBytes = 192 << 20, int MaxFiles = 8192,
    IReadOnlyDictionary<string, string>? PinnedComponents = null)
{
    // Only the catalog requests public recovery hints. Workers replay a fixed selection.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IncludeAlternatives { get; init; }
    /// <summary>A catalog may resolve a unique declared public dependency. A worker
    /// requires the exact pins that were selected during inspection.</summary>
    public bool AutoResolveComponents { get; init; } = true;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PipelineAdapter? Adapter { get; init; }
    // Server configuration can include pins for unrelated families. Keep the
    // caller's explicit choices separate so they cannot silently be discarded.
    internal IReadOnlyDictionary<string, string>? SelectedComponents { get; init; }
    internal IReadOnlyDictionary<string, byte[]>? CheckpointHeaders { get; private init; }
    /// <summary>Maximum extra bytes to coalesce legacy metadata reads on the inspecting server.</summary>
    public int LegacyProbeBytes { get; init; }

    /// <summary>Workers use pinned headers or exact reads. Only repository inspection can prefetch unknown ranges.</summary>
    public HubReadPolicy ForWorker(IReadOnlyDictionary<string, byte[]>? headers) =>
        this with { CheckpointHeaders = headers ?? new Dictionary<string, byte[]>(), LegacyProbeBytes = 0 };
}

public sealed record PipelineFile(string Remote, string Name, long Bytes, string? Digest)
{
    // The pinned, normalized name identifies the actual reader. A .pt, .pth or
    // .ckpt source also becomes .bin. Only a single file spanning the ZIP32
    // boundary can contain a storage whose local header itself needs 64 bits.
    public static bool RequiresZip64Reader(IEnumerable<PipelineFile>? files) =>
        files?.Any(f => f.Bytes > uint.MaxValue && f.Name.EndsWith(".bin", StringComparison.Ordinal)) == true;

    internal byte[]? Content { get; init; }
    // Generated from a checkpoint header. The stage writes it locally, but the model's
    // advertised source size already includes these bytes in the original container.
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    internal bool Embedded { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal byte[]? CheckpointHeader { get; init; }
    // Recorded per shard by inspection and independently checked against the
    // pinned torch.save directory and tensor strides on each provider.
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    internal bool TorchRows { get; init; }
    public ComponentSource? Component { get; init; }
    internal string? TensorPrefix { get; init; }
    // Chosen by trusted import code, never deserialized from a model or a network job.
    internal ComponentCheckpoint? Checkpoint { get; init; }
    internal bool ComponentVocabulary { get; init; }
    internal bool IsDescription => Embedded && Name is "model_index.json" or "text_encoder.config.json" or "text_encoder_2.config.json"
        or "transformer.config.json" or "transformer_2.config.json" or "vae.config.json" or "scheduler_config.json"
        or DenoisingPlan.Name;
}
public sealed partial record PipelineBundle(string Repository, string Revision, string Tag, string Architecture,
    string License, IReadOnlyList<PipelineFile> Files)
{
    // The adapter revision is part of the capability advertised to the dispatcher.
    public const string Runtime = "dotnet-pipelines-v1";
    // A storage requirement must not enable a new program, partition or guidance mode.
    internal bool ComponentProgram { get; private init; }
    /// <summary>The assigned provider must support both the selected program and all its checkpoint readers.</summary>
    public bool RequiresComponentRuntime
    {
        get => ComponentProgram || PipelineFile.RequiresZip64Reader(Files);
        init => ComponentProgram = value;
    }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PipelineAdapter? Adapter { get; init; }
    /// <summary>Immutable public dependencies resolved with the primary revision.
    /// Workers must replay these pins and may never resolve a floating base.</summary>
    public IReadOnlyDictionary<string, string> ComponentPins { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
    internal WeightSlice[]? Index { get; init; }
    public TensorProgram? Program { get; init; }
    public HubRevision? Decoder { get; init; }
    public bool Supports(string task) => Program?.Supports(task) == true;
    public PipelineBundle ForCatalog() => this with
    {
        Index = null, Files = Files.Select(f => f.Content == null || f.IsDescription ? f : f with { Content = null }).ToArray()
    };
    public PipelineNetwork? Network { get; init; }
    public PipelineLayout? Layout { get; init; }
    public long Bytes => Files.Sum(f => f.Embedded ? 0 : f.Bytes);
    /// <summary>Worker vocabulary size after any conversion. A tokenizer.json supersedes split BPE files.</summary>
    public long VocabularyBytes => checked(PrimaryVocabularyBytes + Files
        .Where(f => LocalVocabulary.Additional(f.Name) || f.Name == LocalVocabulary.ByteConfiguration).Sum(f => f.Bytes));
    private long PrimaryVocabularyBytes => Files.FirstOrDefault(f => f.Name == "tokenizer.json") is { } tokenizer
        ? checked(tokenizer.Bytes + (SentencePiece?.Mapping?.EncoderVocabularyBytes ?? 0L)) :
        Files.Where(f => f.Name is "vocab.json" or "merges.txt" or "vocab.txt" or "spiece.model" or
            "tokenizer.model" or "sentencepiece.bpe.model" or "sentencepiece.model" or "tokenizer.model.v3").Sum(f => f.Bytes);

    /// <summary>Paired tokenizers segment only the source at the input boundary.
    /// A terminal stage also needs the source to reconstruct the exact window boundaries.</summary>
    public long VocabularyFor(LayerRange layers)
    {
        var network = Network ?? Layout?.Network;
        if (network == null) return VocabularyBytes;
        if (!network.UsesTokenizer(layers)) return 0;
        return SentencePiece?.Mapping is { } paired && layers.End != network.Blocks
            ? paired.EncoderVocabularyBytes : VocabularyBytes;
    }

    public string CacheKey => ComponentSelection.Uri(Repository, Revision, ComponentPins, Adapter);
}

public sealed partial class HubClient
{
    // Staged files contain model data only. Convert tensor-only ZIP records to SafeTensors before execution.
    private static readonly HashSet<string> Metadata = new(StringComparer.Ordinal)
    {
        "config.json", "processor_config.json", "preprocessor_config.json", "image_processor_config.json",
        "feature_extractor_config.json", "video_preprocessor_config.json", "generation_config.json",
        "tokens.json", "tokenizer.json", "tokenizer_config.json", "special_tokens_map.json", "added_tokens.json",
        "vocab.txt", "vocab.json", "merges.txt", "tokenizer.model", "spiece.model", "sentencepiece.bpe.model",
        "chat_template.json", "chat_template.jinja", "model.safetensors.index.json", "pytorch_model.bin.index.json", "normalizer.json",
        "sentencepiece.model", "tokenizer.model.v3", "bpe.codes", "vocab.bpe",
        PairedSentencePiece.Source, PairedSentencePiece.Target, PairedSentencePiece.TargetVocabulary
    };

    [GeneratedRegex(@"\A(?:model(?:-\d{5}-of-\d{5})?\.safetensors|pytorch_model(?:-\d{5}-of-\d{5})?\.bin)\z", RegexOptions.CultureInvariant)]
    private static partial Regex WeightFile();

    private static bool CompatibilityMetadata(string name) =>
        name is "tokenizer.json" or "tokenizer_config.json" or "special_tokens_map.json" or
            "added_tokens.json" or "chat_template.jinja" or "chat_template.json" or "normalizer.json";

    public async Task<PipelineBundle> InspectAsync(string repository, string? revision, CancellationToken ct,
        HubReadPolicy? policy = null)
    {
        policy ??= new HubReadPolicy();
        var bundle = await InspectSelectedAsync(repository, revision, ct, policy);
        ComponentSelection.Check(policy.SelectedComponents, bundle.ComponentPins, policy.Adapter, bundle.Adapter);
        return bundle;
    }

    private async Task<PipelineBundle> InspectSelectedAsync(string repository, string? revision, CancellationToken ct,
        HubReadPolicy policy)
    {
        var location = HubLocation.Parse(repository);
        var manifest = await ReadRepositoryAsync(location.Repository, revision, policy, ct);
        bool expertFiles = HasPairedVolumes(location, manifest);
        if (!expertFiles && location.Folder.Length > 0) manifest = Subdirectory(manifest, location.Folder);
        bool graph = manifest.Files.Any(f => IsRepositoryPath(f.Remote) && f.Remote.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase));
        bool? hasLibrary = null;
        try
        {
            if (policy.Adapter is { } adapter)
                return await InspectAdapterAsync(repository, location, manifest, policy, adapter, ct);
            if (expertFiles) return await InspectPairedVolumesAsync(repository, location, manifest, policy, ct);
            if (location.Checkpoint?.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) == true ||
                location.Checkpoint == null && manifest.Files.Any(IsGguf) &&
                !manifest.Files.Any(f => f.Remote == "model_index.json" || WeightFile().IsMatch(f.Remote) ||
                    f.Remote.EndsWith(".safetensors", StringComparison.Ordinal) && !f.Remote.Contains('/')))
                return await InspectGgufAsync(repository, location, manifest, policy, ct);
            if (location.Checkpoint != null)
                return await InspectEmbeddedAsync(repository, location, manifest, policy, ct);
            if (manifest.Files.Any(f => f.Remote == "model_index.json"))
                return await InspectDiffusionAsync(repository, manifest, policy, ct);
            if (manifest.Files.Any(f => f.Remote == "modular_model_index.json") &&
                await InspectModularVideoAsync(repository, manifest, policy, ct) is { } modular)
                return modular;
            if (manifest.Files.Any(f => f.Remote == "high_noise_model/config.json") &&
                manifest.Files.Any(f => f.Remote == "low_noise_model/config.json"))
                return await InspectExpertDiffusionAsync(repository, manifest, policy, ct);
            if (!manifest.Files.Any(f => f.Remote == "config.json"))
                return await InspectEmbeddedAsync(repository, location, manifest, policy, ct);
            var metadata = manifest.Files.Single(f => f.Remote == "config.json");
            var content = await ReadFileAsync(location.Resolve(manifest.Revision, metadata.Remote),
                policy.MaxMetadataBytes, ct);
            if (metadata.Digest != null) CheckDescription(metadata, content);
            using var config = CheckpointDescription(content);
            hasLibrary = DeclaredLibrary(config.RootElement) != null;
            return await InspectCheckpointAsync(repository, manifest, metadata, content, config.RootElement, policy, ct);
        }
        catch (ModelLoadException) { throw; }
        catch (Exception ex) when (policy.IncludeAlternatives &&
            ex is NotSupportedException or InvalidDataException or KeyNotFoundException or JsonException or DivideByZeroException or OverflowException)
        {
            // Paired experts inspect both folders together. The picker expects paths
            // relative to just the folder the user selected, like every other import.
            if (expertFiles && location.Folder.Length > 0) manifest = Subdirectory(manifest, location.Folder);
            throw await DescribeFailureAsync(location, manifest, policy, ex, hasLibrary, ct);
        }
        catch (NotSupportedException) when (graph)
        {
            throw new NotSupportedException(TensorProgram.Graph);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or JsonException or DivideByZeroException or OverflowException)
        {
            throw new NotSupportedException(graph ? TensorProgram.Graph : TensorProgram.Incomplete, ex);
        }
    }

    private async Task<PipelineBundle> InspectCheckpointAsync(string repository, PublicRepository manifest,
        PipelineFile metadata, byte[] content, JsonElement config, HubReadPolicy policy, CancellationToken ct)
    {
        var commit = manifest.Revision;
        var sources = manifest.Files;
        if (await InspectVideoComponentsAsync(repository, manifest, config, metadata, content,
            policy, ct) is { } components)
            return components;
        bool compat = !sources.Any(f => f.Remote == "tokenizer.json") &&
            sources.Any(f => f.Remote == LocalVocabulary.Compatibility + "tokenizer.json");
        string? native = compat ? null : SentencePiecePrefix(sources);
        var selected = new List<PipelineFile>();
        foreach (var file in sources)
        {
            string remote = file.Remote;
            if (native != null && PieceMetadata(remote)) continue;
            bool tokenizer = compat && remote.StartsWith(LocalVocabulary.Compatibility, StringComparison.Ordinal);
            var name = tokenizer ? remote[LocalVocabulary.Compatibility.Length..] : remote;
            if (tokenizer && !CompatibilityMetadata(name)) continue;
            if (native != null && remote.StartsWith(native, StringComparison.Ordinal) &&
                PieceMetadata(remote[native.Length..])) name = remote[native.Length..];
            if (compat && !tokenizer && (CompatibilityMetadata(name) || name is "merges.txt" or "vocab.json" or "vocab.txt"))
                continue;
            bool weight = WeightFile().IsMatch(name);
            if (!weight && !Metadata.Contains(name)) continue;
            if (weight && tokenizer || !weight && file.Bytes > policy.MaxMetadataBytes)
                throw new NotSupportedException("Unexpected file size in the model manifest.");
            selected.Add(file with { Name = name });
        }
        var checkpoint = await SelectWeightsAsync(repository, manifest, selected, policy, ct);
        bool useIndex = checkpoint.Length > 1 && checkpoint[0].Name.EndsWith(".safetensors", StringComparison.Ordinal);
        selected.RemoveAll(f => IsWeight(f) || IsIndex(f) && (!useIndex || f.Name != "model.safetensors.index.json"));
        selected.AddRange(checkpoint);
        ValidateFiles(selected, policy);
        var bundle = new PipelineBundle(repository, commit, manifest.Tag, "", manifest.License, selected);
        var codec = await ReadCodecAsync(bundle, config, manifest, selected, policy, ct);
        return await DescribeAsync(bundle, config, policy, ct, audioCodec: codec);
    }

    /// <summary>Source and destination are both derived from a pinned, independently resolved allowlist.</summary>
    public async Task DownloadAsync(PipelineBundle bundle, PipelineFile file, string destination, CancellationToken ct)
    {
        if (!HubLocation.Valid(bundle.Repository) || !HubRevision.ValidCommit(bundle.Revision) ||
            !IsAllowed(file))
            throw new InvalidDataException("Bad model file.");
        if (file.Name == "tokenizer.json" && bundle.SentencePiece is { } source)
        {
            var tokenizer = await PipelineTokenizerAsync(bundle, file, source, ct);
            await using var targetFile = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
            await targetFile.WriteAsync(tokenizer, ct);
            return;
        }
        if (file.Content is { } content)
        {
            bool description = file.IsDescription || file.Name is "transformer.config.json" or "transformer_2.config.json"
                or "text_encoder.config.json" or "text_encoder_2.config.json" or
                "tokenizer_config.json" or "special_tokens_map.json";
            if (!description && file.Name is not ("config.json" or "tokenizer.json") ||
                content.Length != file.Bytes || description &&
                file.Digest != Convert.ToHexStringLower(SHA256.HashData(content)))
                throw new InvalidDataException("Invalid checkpoint metadata.");
            await using var config = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
            await config.WriteAsync(content, ct);
            return;
        }
        if (file.Bytes >= RangeThreshold && IsWeight(file))
        {
            await DownloadShardAsync(bundle, file, destination, ct);
            return;
        }
        var uri = Address(bundle, file);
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
