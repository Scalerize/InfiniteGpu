using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private static bool Compact(PipelineBundle bundle, PipelineNetwork network, LayerRange layers) =>
        layers.Section != null || network.ImageLayout != null || network.PatchDetection?.Positions != null || network.SpeechTask != null ||
        network.SequenceTables != null || network.PatchVideo is { Classes: 0 } || network.RemovedImageHead != null ||
        network.Pyramid != null ||
        network.CodecEncoder != null || network.Contrastive is { FeaturesOnly: true } || bundle.Files.Any(IsGguf) ||
        layers.Count < network.Blocks || network.Family is PipelineFamily.Vits or PipelineFamily.Diffusion ||
        bundle.Index?.Any(w => !network.Includes(w.Name, layers)) == true ||
        bundle.Files.Any(f => IsConverted(f.Name) || f.Name.EndsWith(".bin", StringComparison.Ordinal) ||
            IsWeight(f) && f.Name != f.Remote);

    internal static bool StageMetadata(string name, PipelineNetwork network, LayerRange layers) => name switch
    {
        _ when LocalVocabulary.Additional(name) => network.UsesTokenizer(layers),
        "tokenizer.json" or "tokenizer_config.json" or LocalVocabulary.ByteConfiguration or "special_tokens_map.json" or "added_tokens.json" or
        "vocab.txt" or "vocab.json" or "merges.txt" or "tokenizer.model" or "spiece.model" or "sentencepiece.bpe.model" or
        "chat_template.json" or "chat_template.jinja" or "normalizer.json" or "sentencepiece.model" or "tokenizer.model.v3" or
        "bpe.codes" or "vocab.bpe" or PairedSentencePiece.Source => network.UsesTokenizer(layers),
        "generation_config.json" when network.Hybrid is { } route => route.Tokenizer(layers),
        "generation_config.json" when network.SequenceTables is { EncoderOnly: true } || network.SequenceClassifier != null => false,
        "generation_config.json" or "preprocessor_config.json" when network.CodecEncoder != null => false,
        "generation_config.json" when network.HasSpeechOutputs => network.SpeechEncoder != null && network.UsesTokenizer(layers),
        "preprocessor_config.json" when network.SpeechEncoder != null => layers.Start == 0,
        "preprocessor_config.json" when network.Windows is { Acoustic: true } windows =>
            !windows.TextOnly && layers.Start == 0,
        "tokens.json" when network.Zipformer != null => network.UsesTokenizer(layers),
        "generation_config.json" when network.Contrastive != null => false,
        "generation_config.json" when network.PatchVideo != null => false,
        "processor_config.json" or "preprocessor_config.json" or "video_preprocessor_config.json"
            when network.Contrastive != null || network.PatchVideo != null => layers.Start == 0,
        "processor_config.json" or "preprocessor_config.json" or "video_preprocessor_config.json"
            when network.GridPrompt != null || network.PatchPrompt != null || network.LanguageRoot != null =>
                layers.Start == 0 && network.LanguageRoot == null,
        "processor_config.json" or "preprocessor_config.json" when network.Hybrid is { } route =>
            layers.Start == 0 && route.Bridge > 0,
        "video_preprocessor_config.json" when network.Hybrid is { } route => layers.Start == 0 && route.Video,
        "processor_config.json" or "image_processor_config.json" or "preprocessor_config.json" or
            "video_preprocessor_config.json" when network.Gated is { } gated =>
            gated.VisionConfig != null && layers.Start == 0,
        "generation_config.json" or "tokens.json" => layers.End == network.Blocks,
        // The text layer count disambiguates variable-length decoder ranges from a legacy three-block plan.
        "text_encoder.config.json" when network.Denoising is { } path =>
            path.Decoder != null || path.Joint != null || path.DualStream != null || path.AudioVideo != null ||
                path.Ltx != null || path.Packed != null ||
                layers.Start < path.Denoise,
        "text_encoder.config.json" when network.Family == PipelineFamily.Diffusion => layers.Start <= 1,
        "text_encoder.config.json" or "image_encoder.config.json" => layers.Start == 0,
        "scheduler_config.json" when network.Denoising is { } path =>
            layers.Start <= path.LastDenoise && layers.End > path.Denoise,
        "scheduler_config.json" => layers.Start <= 1 && layers.End > 1,
        _ => true
    };

    private static IEnumerable<PipelineFile> MetadataFor(PipelineBundle bundle, PipelineNetwork network, LayerRange layers)
    {
        if (bundle.Files.Any(f => string.Equals(f.Name, DenoisingPlan.Name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("A model cannot supply its worker assignment descriptor.");
        var metadata = bundle.Files.Where(f => !IsWeight(f) && !IsIndex(f) && StageMetadata(f.Name, network, layers) &&
            (bundle.SentencePiece?.Mapping == null || f.Name != "tokenizer.json" || layers.End == network.Blocks));
        if (network.Denoising is not { } path ||
            path.ExpertPartitionVersion == null && layers.Section == null) return metadata;
        if (!bundle.RequiresComponentRuntime) throw new InvalidDataException("Denoising phases require a component worker.");
        return metadata.Append(DenoisingPlan.For(path, layers, bundle.Layout));
    }

    internal static PipelineFile[] StageFiles(PipelineBundle bundle, LayerRange layers)
    {
        var network = bundle.Network ?? throw new InvalidDataException("Missing pipeline configuration.");
        layers.Validate(network.Blocks);
        if (!HubLocation.Valid(bundle.Repository) || !HubRevision.ValidCommit(bundle.Revision) ||
            bundle.Files.Any(f => !IsAllowed(f)))
            throw new InvalidDataException("Bad model file.");
        return Compact(bundle, network, layers)
            ? MetadataFor(bundle, network, layers)
                .Append(new PipelineFile("model.safetensors", "model.safetensors", 0, null)).ToArray()
            : bundle.Files.ToArray();
    }

    public async Task<long> MaterializeAsync(PipelineBundle bundle, LayerRange layers, HubReadPolicy policy,
        string directory, CancellationToken ct)
    {
        var network = bundle.Network ?? throw new InvalidDataException("Missing pipeline configuration.");
        layers.Validate(network.Blocks);
        if (Compact(bundle, network, layers)) return await DownloadStageAsync(bundle, layers, policy, directory, ct);
        await Parallel.ForEachAsync(bundle.Files,
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 3 },
            async (file, token) => await DownloadAsync(bundle, file, Path.Combine(directory, file.Name), token));
        return bundle.Bytes;
    }

    private sealed record ComponentDirectories(IReadOnlyDictionary<string, GgufHeader>? Gguf,
        IReadOnlyDictionary<string, byte[]>? Preloaded)
    {
        internal long HeaderBytes { get; set; }
    }

    /// <summary>Read immutable headers only. Keep block totals in the API cache, never tensor data or end-user input.</summary>
    public async Task<PipelineBundle> MeasureAsync(PipelineBundle bundle, HubReadPolicy policy, CancellationToken ct)
    {
        if (bundle.Layout != null) return bundle;
        var network = bundle.Network ?? throw new InvalidDataException("Missing pipeline configuration.");
        var tensors = await ReadHeadersAsync(bundle, policy, ct);
        var metadata = bundle.Files.Where(f => !IsWeight(f)).Sum(f => f.Bytes);
        var layout = network.Measure(tensors, metadata, bundle.Decoder?.Config);
        return bundle with { Network = layout.Network, Layout = layout };
    }

    private async Task<WeightSlice[]> ReadHeadersAsync(PipelineBundle bundle, HubReadPolicy policy, CancellationToken ct,
        JsonElement? description = null, int? queryWidth = null, List<PipelineFile>? catalog = null,
        ComponentDirectories? components = null)
    {
        if (!HubLocation.Valid(bundle.Repository) || !HubRevision.ValidCommit(bundle.Revision) ||
            bundle.Files.Count > policy.MaxFiles) throw new InvalidDataException("Invalid checkpoint.");
        var shards = bundle.Files.Where(IsWeight).ToArray();
        if (shards.Length == 0) throw new InvalidDataException("Missing model weights.");
        var entries = new WeightSlice[shards.Length][];
        int torchFiles = shards.Count(f => f.Name.EndsWith(".bin", StringComparison.Ordinal));
        var retained = catalog != null && torchFiles > 0 ? new PipelineFile?[shards.Length] : null;
        int budget = torchFiles == 0 ? 0 : CheckpointHeaders.Remaining(policy.CheckpointHeaders,
            shards.Select(f => f.Remote).ToHashSet(StringComparer.Ordinal)) / torchFiles;
        long totalHeader = 0;
        // A composed bundle can span independent repositories. Limit concurrent
        // requests to a single origin during metadata-only inspection and replay.
        int parallel = shards.Select(f => f.Component?.Repository ?? bundle.Repository)
            .Distinct(StringComparer.Ordinal).Skip(1).Any() ? 1 : HeaderReaders;
        await Parallel.ForEachAsync(Enumerable.Range(0, shards.Length),
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = parallel }, async (i, token) =>
            {
                var file = shards[i];
                if (!IsAllowed(file) || file.Bytes < 10) throw new InvalidDataException("Invalid weight shard.");
                var uri = Address(bundle, file);
                string prefix = file.TensorPrefix ?? (file.Checkpoint == null && bundle.Files.Any(f => f.Name == "model_index.json") &&
                    file.Remote.IndexOf('/') is int slash && slash > 0 ? file.Remote[..slash] + "." : "");
                WeightSlice Annotate(WeightSlice t) => prefix.Length == 0 ? t : t with { Name = prefix + t.Name };
                if (file.Checkpoint != null && ComponentCheckpoint.Gguf(file.Name))
                {
                    var directory = components?.Gguf?.GetValueOrDefault(file.Name) ??
                        await GgufDirectoryAsync(uri, file.Bytes, policy, false, token);
                    if (Interlocked.Add(ref totalHeader, directory.DataOffset) > policy.MaxMetadataBytes)
                        throw new InvalidDataException("Checkpoint headers exceed server metadata policy.");
                    entries[i] = GgmlRows.Component(directory, file.Name);
                    return;
                }
                if (IsConverted(file.Name))
                {
                    var (weights, headerSize) = await ReadConvertedAsync(uri, file, policy, token);
                    if (Interlocked.Add(ref totalHeader, headerSize) > policy.MaxMetadataBytes)
                        throw new InvalidDataException("Checkpoint headers exceed server metadata policy.");
                    entries[i] = weights.Select(Annotate).ToArray();
                    return;
                }
                if (file.Name.EndsWith(".bin", StringComparison.Ordinal))
                {
                    int readers = Math.Max(1, HeaderReaders / shards.Length);
                    var (index, packed) = await TorchIndexAsync(uri, file, policy, readers, retained == null ? 0 : budget, token);
                    bool rows = index.HasTensorRanges;
                    if (file.TorchRows && !rows) throw new InvalidDataException("Mismatched torch.save tensor layout.");
                    if (retained != null) retained[i] = file with { CheckpointHeader = packed, TorchRows = rows };
                    if (Interlocked.Add(ref totalHeader, index.MetadataBytes) > policy.MaxMetadataBytes)
                        throw new InvalidDataException("Checkpoint headers exceed server metadata policy.");
                    entries[i] = index.Weights.Select(Annotate).OrderBy(x => x.Offset).ToArray();
                    return;
                }
                // Read the framing first. Even a small checkpoint must not disclose another stage's weights.
                var header = components?.Preloaded?.GetValueOrDefault(file.Name);
                long count;
                if (header != null) count = header.LongLength;
                else
                {
                    var leading = new byte[sizeof(long)];
                    await ReadRangeAsync(uri, 0, leading, file.Bytes, token);
                    count = BinaryPrimitives.ReadInt64LittleEndian(leading);
                }
                if (count < 2 || count > policy.MaxHeaderBytes || count > file.Bytes - 8 ||
                    Interlocked.Add(ref totalHeader, count + sizeof(long)) > policy.MaxMetadataBytes)
                    throw new InvalidDataException("SafeTensors header exceeds server metadata policy.");
                if (header == null)
                {
                    header = GC.AllocateUninitializedArray<byte>((int)count);
                    await ReadRangeAsync(uri, sizeof(long), header, file.Bytes, token);
                }
                var map = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
                SafeTensorArchive.ParseHeader(map, file.Name, header, file.Bytes);
                entries[i] = map.Values.Select(Annotate).OrderBy(x => x.Offset).ToArray();
            });
        if (components != null) components.HeaderBytes = totalHeader;
        if (retained != null && catalog != null)
        {
            // The shard array preserves catalog order, also for mixed component bundles.
            for (int i = 0, shard = 0; i < catalog.Count; i++)
            {
                if (!IsWeight(catalog[i])) continue;
                if (retained[shard++] is { } file) catalog[i] = file;
            }
        }
        // A catalog entry drops the index. Apply the same semantic state binding
        // whenever an assignment reconstructs its physical tensor directory.
        for (int i = 0; i < shards.Length; ++i)
            if (shards[i].Checkpoint is { } component) entries[i] = component.Bind(entries[i]);
        var result = entries.SelectMany(e => e).ToArray();
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (result.Any(slice => !names.Add(slice.Name))) throw new InvalidDataException("Duplicate model tensor.");
        return JoinedProjections.Expand(result, queryWidth ?? bundle.Decoder?.Config.Shape.QueryWidth, description);
    }

    private static Uri Address(PipelineBundle bundle, PipelineFile file) => Address(bundle.Repository, bundle.Revision, file);

    private static Uri Address(string repository, string revision, PipelineFile file) =>
        file.Component?.Address ?? HubLocation.Parse(repository).Resolve(revision, file.Remote);

    /// <summary>Materialize just the assigned block interval, using a local index with contiguous offsets.</summary>
    public async Task<long> DownloadStageAsync(PipelineBundle bundle, LayerRange layers, HubReadPolicy policy,
        string directory, CancellationToken ct)
    {
        var network = bundle.Network ?? throw new InvalidDataException("Missing pipeline configuration.");
        layers.Validate(network.Blocks);
        var headers = bundle.Index ?? network.StageIndex(await ReadHeadersAsync(bundle, policy, ct));
        var weights = headers.Where(t => network.Includes(t.Name, layers)).ToArray();
        if (layers.Section is { } section)
        {
            var layout = bundle.Layout ?? network.Measure(headers, 0, bundle.Decoder?.Config);
            var expected = layout.TensorBytes(layers.Start, section);
            weights = EncoderProjection.Select(weights, section, network.PackedRows, network.PairedAttention(layers.Start));
            if (weights.Sum(t => t.Length) != expected.Transfer)
                throw new InvalidDataException("Encoder section does not match the pinned checkpoint.");
        }
        // The last speech encoder block already applied the output normalization.
        // Like text pooling, the final feature reduction only needs activations.
        bool pooling = layers.Count == 1 && layers.End == network.Blocks && layers.Section == null &&
            (network.Family switch
            {
                PipelineFamily.Encoder when network.TextEncoder?.PairScore != true =>
                    bundle.Supports("feature-extraction") || bundle.Supports("sentence-similarity") ||
                    bundle.Tag is "feature-extraction" or "sentence-similarity",
                PipelineFamily.SpeechEncoder when network.SpeechEncoder?.Task == "audio-feature-extraction" =>
                    bundle.Supports("audio-feature-extraction"),
                _ => false
            });
        if (weights.Length == 0 && !pooling) throw new InvalidDataException("Missing stage weights.");

        var metadata = MetadataFor(bundle, network, layers).ToArray();
        if (metadata.Sum(f => f.Bytes) > policy.MaxMetadataBytes) throw new InvalidDataException("Oversized metadata.");
        var files = bundle.Files.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var groups = TransferGroups(ContiguousRanges(weights).SelectMany(SplitPart));
        var header = CompactHeader(weights);
        if (header.Length > policy.MaxHeaderBytes) throw new InvalidDataException("Oversized stage header.");
        var destination = Path.Combine(directory, "model.safetensors");
        var access = weights.Any(TensorTransfer.NeedsScratch) ? FileAccess.ReadWrite : FileAccess.Write;
        await using var model = new FileStream(destination, FileMode.CreateNew, access, FileShare.None, 1,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
        await model.WriteAsync(header, ct);
        long total = weights.Sum(w => w.Length);
        model.SetLength(checked(header.Length + total));
        var parallel = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 };
        await Parallel.ForEachAsync(groups, parallel,
            (parts, token) => WriteGroupAsync(model, bundle, files[parts[0].File], parts, header.Length, token));
        await Parallel.ForEachAsync(metadata, parallel,
            async (file, token) => await DownloadAsync(bundle, file, Path.Combine(directory, file.Name), token));
        if (total > 0) WeightTraffic.Add(total);
        return checked(total + metadata.Sum(m => m.Bytes));
    }

    private const long RangeThreshold = 32L << 20;

    // A single large contiguous matrix should not leave all other transfer slots idle.
    private static IEnumerable<FilePart> SplitPart(FilePart part)
    {
        if (part.SourceLayout != null)
        {
            yield return part;
            yield break;
        }
        int count = (int)Math.Clamp(part.Length / RangeThreshold, 1, 4);
        long step = part.Length / count;
        for (int i = 0; i < count; i++)
        {
            long offset = i * step;
            yield return new(part.File, checked(part.Start + offset), checked(part.Local + offset),
                i == count - 1 ? part.Length - offset : step, i == 0 ? part.PreviousPayloadEnd : -1);
        }
    }

    // Stored torch.save records are separated by a local ZIP header and alignment padding.
    // Read those small gaps once, strip them in memory and never expose them to the sandbox.
    private static IEnumerable<FilePart[]> TransferGroups(IEnumerable<FilePart> parts)
    {
        var group = new List<FilePart>();
        foreach (var part in parts)
        {
            if (group.Count > 0)
            {
                var previous = group[^1];
                long end = checked(previous.Start + previous.Length);
                if (previous.File != part.File || part.PreviousPayloadEnd != end || part.Start < end ||
                    previous.SourceLayout?.SourceLayout is { Stride: > 0 } ||
                    (previous.SourceLayout == null) != (part.SourceLayout == null) ||
                    part.Start + part.Length - group[0].Start > RangeThreshold)
                {
                    yield return group.ToArray();
                    group.Clear();
                }
            }
            group.Add(part);
        }
        if (group.Count != 0) yield return group.ToArray();
    }

    private async ValueTask WriteGroupAsync(FileStream model, PipelineBundle bundle, PipelineFile file, FilePart[] parts,
        int headerBytes, CancellationToken token)
    {
        if (parts[0].SourceLayout != null)
        {
            await WriteConvertedAsync(model, bundle, file, parts, headerBytes, token);
            return;
        }
        if (parts.Length == 1)
        {
            await WriteRangeAsync(model, bundle, file, parts[0], headerBytes, token);
            return;
        }
        long position = parts[0].Start, end = checked(parts[^1].Start + parts[^1].Length);
        long output = checked(headerBytes + parts[0].Local);
        using var range = new RangeReader(this, Address(bundle, file), position, end - 1, file.Bytes, token);
        var buffer = ArrayPool<byte>.Shared.Rent(131072);
        try
        {
            int current = 0;
            while (position < end)
            {
                int read = await range.ReadAsync(buffer.AsMemory(0, (int)Math.Min(end - position, buffer.Length)));
                int kept = 0;
                while (current < parts.Length && parts[current].Start < position + read)
                {
                    var item = parts[current];
                    long first = Math.Max(position, item.Start);
                    long last = Math.Min(position + read, item.Start + item.Length);
                    int count = checked((int)(last - first));
                    buffer.AsSpan((int)(first - position), count).CopyTo(buffer.AsSpan(kept));
                    kept += count;
                    if (last < item.Start + item.Length) break;
                    current++;
                }
                if (kept > 0) await RandomAccess.WriteAsync(model.SafeFileHandle, buffer.AsMemory(0, kept), output, token);
                output += kept;
                position += read;
            }
            if (output != headerBytes + parts[^1].Local + parts[^1].Length)
                throw new InvalidDataException("Incomplete weight group.");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private async ValueTask WriteRangeAsync(FileStream model, PipelineBundle bundle, PipelineFile file, FilePart part,
        int headerBytes, CancellationToken token)
    {
        var uri = Address(bundle, file);
        using var range = new RangeReader(this, uri, part.Start, checked(part.Start + part.Length - 1), file.Bytes, token);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(131072);
        try
        {
            long written = 0;
            while (written < part.Length)
            {
                int read = await range.ReadAsync(buffer.AsMemory(0, (int)Math.Min(part.Length - written, buffer.Length)));
                await RandomAccess.WriteAsync(model.SafeFileHandle, buffer.AsMemory(0, read),
                    checked(headerBytes + part.Local + written), token);
                written += read;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private async Task DownloadShardAsync(PipelineBundle bundle, PipelineFile file, string destination, CancellationToken ct)
    {
        await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
        target.SetLength(file.Bytes);
        var parts = SplitPart(new(file.Name, 0, 0, file.Bytes));
        await Parallel.ForEachAsync(parts, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 },
            (part, token) => WriteRangeAsync(target, bundle, file, part, 0, token));
        WeightTraffic.Add(file.Bytes);
        if (file.Digest == null) return;
        target.Position = 0;
        var digest = await System.Security.Cryptography.SHA256.HashDataAsync(target, ct);
        if (!Convert.ToHexString(digest).Equals(file.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Corrupt model shard.");
    }

    internal static byte[] CompactHeader(IReadOnlyList<WeightSlice> weights)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            GgmlRows.Write(json, weights);
            long position = 0;
            foreach (var weight in weights)
            {
                json.WriteStartObject(weight.Name);
                json.WriteString("dtype", weight.DType);
                json.WriteStartArray("shape");
                foreach (long d in weight.Dimensions) json.WriteNumberValue(d);
                json.WriteEndArray();
                json.WriteStartArray("data_offsets");
                json.WriteNumberValue(position);
                position = checked(position + weight.Length);
                json.WriteNumberValue(position);
                json.WriteEndArray();
                json.WriteEndObject();
            }
            json.WriteEndObject();
        }
        int size = checked((buffer.WrittenCount + 7) & ~7);
        var result = new byte[checked(size + 8)];
        BinaryPrimitives.WriteInt64LittleEndian(result, size);
        buffer.WrittenSpan.CopyTo(result.AsSpan(8));
        result.AsSpan(8 + buffer.WrittenCount).Fill((byte)' ');
        return result;
    }

    private sealed record FilePart(string File, long Start, long Local, long Length, long PreviousPayloadEnd = -1,
        WeightSlice? SourceLayout = null);

    private static IEnumerable<FilePart> ContiguousRanges(WeightSlice[] weights)
    {
        long offset = 0;
        for (int i = 0; i < weights.Length;)
        {
            var slice = weights[i++];
            if (slice.SourceLayout is { } source)
            {
                yield return new(slice.File, slice.Offset, offset, checked(TensorSource.End(slice) - slice.Offset),
                    source.PreviousEnd, slice);
                offset = checked(offset + slice.Length);
                continue;
            }
            long length = slice.Length;
            while (i < weights.Length && weights[i].SourceLayout == null && weights[i].File == slice.File &&
                weights[i].Offset == slice.Offset + length)
                length = checked(length + weights[i++].Length);
            if (length > 0) yield return new(slice.File, slice.Offset, offset, length, slice.PreviousPayloadEnd);
            offset = checked(offset + length);
        }
    }
}
