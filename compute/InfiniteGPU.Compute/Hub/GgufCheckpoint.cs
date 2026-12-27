using System.Security.Cryptography;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private static bool IsGguf(PipelineFile file) => !file.Remote.Contains('/') && IsRepositoryPath(file.Remote)
        && file.Remote.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);

    private static PipelineFile[] GgufFiles(PublicRepository manifest, HubLocation location, HubReadPolicy policy)
    {
        var entries = new Dictionary<string, PipelineFile>(StringComparer.Ordinal);
        foreach (var file in manifest.Files.Where(IsGguf))
            if (!entries.TryAdd(file.Remote, file)) throw GgufHeader.Invalid();
        var choices = entries.Keys
            .Where(name => location.Checkpoint == null || name == location.Checkpoint)
            .Select(GgufVolumeName.Parse)
            .Where(set => location.Checkpoint != null || set.Part == 0).ToArray();
        if (choices.Length > 1)
            choices = choices.Where(f => f.Stem.EndsWith(".Q4_K_M", StringComparison.OrdinalIgnoreCase) ||
                f.Stem.EndsWith("-Q4_K_M", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (choices.Length != 1)
            throw new NotSupportedException("Choose a GGUF checkpoint by adding its filename to the model ID.");

        var set = choices[0];
        if (set.Count > policy.MaxFiles || set.Count > entries.Count) throw GgufHeader.Invalid();
        var files = new PipelineFile[set.Count];
        for (int i = 0; i < set.Count; i++)
        {
            if (!entries.TryGetValue(set.File(i), out var part)) throw GgufHeader.Invalid();
            files[i] = part with { Name = GgufSource.Name(i) };
        }
        return files;
    }

    private async Task<GgufHeader> GgufDirectoryAsync(Uri uri, long bytes, HubReadPolicy policy, bool tokenizer,
        CancellationToken ct)
    {
        var ranges = new PinnedRanges(this, uri, bytes);
        return await GgufHeader.ReadAsync(bytes, Math.Min(policy.MaxHeaderBytes, policy.MaxMetadataBytes), tokenizer,
            ranges.ReadAsync, ct);
    }

    private async Task<GgufVolume[]> ReadVolumesAsync(IReadOnlyList<PipelineFile> files, HubLocation location,
        string revision, HubReadPolicy policy, CancellationToken ct)
    {
        var volumes = new GgufVolume[files.Count];
        long total = 0;
        async ValueTask ReadHeaderAsync(int index, CancellationToken cancel)
        {
            var file = files[index];
            var uri = file.Component?.Address ?? location.Resolve(revision, file.Remote);
            var metadata = await GgufDirectoryAsync(uri, file.Bytes, policy, index == 0, cancel);
            if (Interlocked.Add(ref total, metadata.DataOffset) > policy.MaxMetadataBytes) throw GgufHeader.Invalid();
            volumes[index] = new(file.Name, metadata);
        }
        if (files.Count == 1) await ReadHeaderAsync(0, ct);
        else await Parallel.ForAsync(0, files.Count,
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = HeaderReaders }, ReadHeaderAsync);
        return volumes;
    }

    private async Task<PipelineBundle> InspectGgufAsync(string repository, HubLocation location,
        PublicRepository manifest, HubReadPolicy policy, CancellationToken ct)
    {
        var files = GgufFiles(manifest, location, policy);
        var volumes = await ReadVolumesAsync(files, location, manifest.Revision, policy, ct);
        if (PackedVideoState.Matches(key => volumes.Any(v => v.Header.Tensors.Any(t => t.Name == key))))
            return await InspectPackedVolumesAsync(repository, manifest, files, volumes, policy, ct);
        if (volumes[0].Header.Architecture == DiffusionArchitecture.Wan)
            return await InspectGgufDiffusionAsync(repository, manifest, [new(files, volumes)], policy, ct);
        if (volumes[0].Header.Architecture == "bert")
            return EncoderBundle(repository, manifest, files, volumes, policy, ct);
        var archive = new GgufArchive(volumes);
        var header = archive.Metadata;
        var config = archive.Config;
        long vocabulary = GgufVocabulary.Build(header, policy.MaxMetadataBytes, ct).LongLength;
        var source = new GgufSource(files[0].Remote, files[0].Bytes, header.TableOffset, header.DataOffset,
            header.Number("general.alignment", 32), header.Tensors.Count);
        if (files.Length > 1)
        {
            var order = files.Select((file, i) => (file.Name, Number: checked((ushort)i)))
                .ToDictionary(f => f.Name, f => f.Number, StringComparer.Ordinal);
            var logical = WeightLayout.Enumerate(config.Shape, new(0, config.NumHiddenLayers), false);
            var locations = logical.Select(t => order[archive.Resolve(t.Name).File]).ToArray();
            int[] counts = new int[files.Length];
            foreach (ushort volume in locations) counts[volume]++;
            source = source with
            {
                ExtraViews = counts[0] - source.Count,
                Additional = files.Skip(1).Select((file, i) =>
                {
                    var shard = GgufShard.From(file, volumes[i + 1].Header);
                    return shard with { ExtraViews = counts[i + 1] - shard.Count };
                }).ToArray(),
                TensorVolumes = locations
            };
        }
        else source = source with { ExtraViews = archive.Tensors.Count - source.Count };
        var decoder = new HubRevision(repository, manifest.Revision, files.Length > 1, config)
        {
            ReadPolicy = policy with { PinnedComponents = null }, Gguf = source, VocabularyBytes = vocabulary
        };
        decoder.Validate();
        var network = new PipelineNetwork(PipelineFamily.Causal, config.NumHiddenLayers, config.HiddenSize,
            config.IntermediateSize, config.NumAttentionHeads, config.MaxPositionEmbeddings);
        var slices = archive.Tensors.ToArray();
        const string task = "text-generation";
        return new(repository, manifest.Revision, task, header.Architecture, manifest.License, files)
        {
            Program = new(header.Architecture, [task]), Network = network, Decoder = decoder,
            Index = slices, Layout = network.Measure(slices, volumes.Sum(v => v.Header.DataOffset))
        };
    }

    private static PipelineBundle EncoderBundle(string repository, PublicRepository manifest, PipelineFile[] files,
        GgufVolume[] volumes, HubReadPolicy policy, CancellationToken ct)
    {
        var header = volumes[0].Header;
        var encoder = GgufEncoder.Bind(header, GgufArchive.Collect(volumes));
        var tokenizer = GgufVocabulary.Build(header, policy.MaxMetadataBytes, ct);
        long bytes = tokenizer.LongLength + encoder.Config.LongLength;
        if (bytes > policy.MaxMetadataBytes) throw GgufHeader.Invalid();
        var binding = encoder.Binding;
        string task = binding.Program.Supports("feature-extraction") ? "feature-extraction" : "sentence-similarity";
        return new(repository, manifest.Revision, task, binding.Program.Implementation, manifest.License,
            [.. files, MetadataFile("config.json", encoder.Config), MetadataFile("tokenizer.json", tokenizer)])
        {
            Program = binding.Program, Network = binding.Network, Index = encoder.Weights,
            Layout = binding.Network.Measure(encoder.Weights, bytes)
        };

        static PipelineFile MetadataFile(string name, byte[] payload) =>
            new(name, name, payload.Length, Convert.ToHexStringLower(SHA256.HashData(payload))) { Content = payload, Embedded = true };
    }

    private async Task<HubManifest> GgufManifestAsync(HubRevision model, StageDefinition stage,
        TensorShape[] expected, GgufSource source, CancellationToken ct)
    {
        var selected = expected.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var parts = new Dictionary<string, int>(StringComparer.Ordinal);
        var needed = new SortedSet<int>();
        var shape = model.Config.Shape;
        int offset = 0;
        foreach (var logical in WeightLayout.Enumerate(shape, new(0, shape.Layers), false))
        {
            int volume = source.TensorVolumes.Length == 0 ? 0 : source.TensorVolumes[offset++];
            if (!selected.Contains(logical.Name)) continue;
            parts.Add(logical.Name, volume);
            needed.Add(volume);
        }

        // A follower need only read the small directories of volumes containing its tensors.
        // Even a standalone metadata volume is skipped when no weights live there.
        var tensors = new List<GgufTensor>();
        foreach (int i in needed)
        {
            var shard = source.Shard(i);
            string file = GgufSource.Name(i);
            byte[] table = GC.AllocateUninitializedArray<byte>(checked((int)(shard.DataOffset - shard.TableOffset)));
            await ReadRangeAsync(model.File(file), shard.TableOffset, table, shard.Bytes, ct);
            using var reader = new GgufReader(shard.TableOffset, shard.DataOffset, GgufSource.View(table, shard.TableOffset), ct);
            var (directory, start) = await GgufHeader.DirectoryAsync(reader, shard.Count, shard.Alignment, shard.Bytes, ct);
            if (start != shard.DataOffset) throw GgufHeader.Invalid();
            foreach (var item in directory) tensors.Add(item with { Volume = file });
        }
        var slices = GgufDecoder.Index(tensors, GgufSource.LocalName, model.Config, selected);
        var result = new List<HubWeight>(slices.Count);
        foreach (var slice in slices)
        {
            int volume = parts[slice.Name];
            if (slice.File != GgufSource.Name(volume)) throw GgufHeader.Invalid();
            result.Add(new(slice, source.Shard(volume).Bytes));
        }
        return Manifest(model, stage, result);
    }

    private async Task<byte[]> GgufTokenizerAsync(HubRevision model, GgufSource source, CancellationToken ct)
    {
        var uri = model.File(GgufSource.LocalName);
        var data = GC.AllocateUninitializedArray<byte>(checked((int)source.DataOffset));
        await ReadRangeAsync(uri, 0, data, source.Bytes, ct);
        var header = await GgufHeader.ReadAsync(source.Bytes, data.Length, true, GgufSource.View(data, 0), ct);
        if (header.TableOffset != source.TableOffset || header.DataOffset != source.DataOffset ||
            header.Vocabulary != model.Config.VocabSize) throw GgufHeader.Invalid();
        byte[] result = GgufVocabulary.Build(header, model.ReadPolicy.MaxMetadataBytes, ct);
        if (result.LongLength != model.VocabularyBytes) throw GgufHeader.Invalid();
        return result;
    }
}
