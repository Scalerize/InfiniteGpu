namespace InfiniteGPU.Compute.Hub;

internal sealed partial record LibraryIndex
{
    internal static bool Metadata(string file) => file is
        "config.json" or "tokenizer.json" or "tokenizer_config.json" or "special_tokens_map.json" or
        "vocab.json" or "vocab.txt" or "merges.txt" or "sentencepiece.model" or "sentencepiece.bpe.model" or
        "spiece.model" or "tokenizer.model" or "added_tokens.json" or "scheduler_config.json" or
        "preprocessor_config.json" or "processor_config.json";

    internal string[]? Tasks(string tag, IReadOnlyList<PipelineFile> files)
    {
        if (Components.Length is < 2 or > 32 ||
            !files.Any(f => f.Remote.EndsWith("/scheduler_config.json", StringComparison.Ordinal)) ||
            !files.Any(f => f.Remote.EndsWith("/tokenizer_config.json", StringComparison.Ordinal))) return null;
        // The installed library confirms the exact task against its pipeline registry during capture.
        return tag switch
        {
            "text-to-video" => ["text-to-video"],
            "image-to-video" => ["image-to-video"],
            "text-to-image" => ["text-to-image"],
            "" or "any-to-any" => ["text-to-video", "image-to-video", "text-to-image"],
            _ => null
        };
    }

    internal static void WritePipeline(CheckpointSnapshot snapshot, string directory)
    {
        if (snapshot.MetadataFiles is not { Count: >= 2 and <= 512 } metadata || snapshot.Library != "diffusers")
            throw new InvalidDataException("A pipeline index and component descriptions are required.");
        string index = metadata.ContainsKey(Modular) ? Modular : Standard;
        if (!metadata.TryGetValue(index, out var description) || !snapshot.Configuration.AsSpan().SequenceEqual(description))
            throw new InvalidDataException("Invalid pipeline identity.");
        var allowed = Read(index, description).Components.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var shard in snapshot.Shards)
            if (shard.Component == null || !allowed.Contains(shard.Component) ||
                !shard.Remote.StartsWith(shard.Component + "/", StringComparison.Ordinal) ||
                !metadata.ContainsKey(shard.Component + "/config.json"))
                throw new InvalidDataException("A checkpoint does not match the pipeline.");
        foreach (var key in metadata.Keys)
            if (key != index && (key.Split('/') is not [var role, var file] || !allowed.Contains(role) || !Metadata(file)))
                throw new InvalidDataException("Unexpected file in a pipeline description.");
        foreach (var (name, data) in metadata)
        {
            string target = Path.Combine(directory, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            System.IO.File.WriteAllBytes(target, data);
        }
    }
}

public sealed partial class HubClient
{
    /// <summary>Only descriptions and typed parameter directories travel to the local exporter.
    /// No pointers in the index can select a different repository, code file or revision.</summary>
    public async Task<CheckpointSnapshot> SnapshotPipelineAsync(string model, string revision, long maxBytes,
        CancellationToken ct, HubReadPolicy? policy = null)
    {
        var location = HubLocation.Parse(model);
        if (!HubRevision.ValidCommit(revision) || location.Checkpoint != null || maxBytes <= 0)
            throw new ArgumentException("Select a pipeline folder at a fixed revision.");
        policy ??= new();
        var root = await ReadRepositoryAsync(location.Repository, revision, policy, ct);
        var source = location.Folder.Length == 0 ? root : Subdirectory(root, location.Folder);
        var index = await ReadLibraryIndexAsync(location, source, policy, ct);
        if (source.IsAdapter || index?.Tasks(source.Tag, source.Files) == null)
            throw new NotSupportedException("A complete local library pipeline is required.");

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [index.File] = index.Bytes };
        var shards = new List<SnapshotShard>();
        long metadata = index.Bytes.LongLength, weights = 0, headers = 0;
        foreach (var component in index.Components.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            string role = component.Name, folder = role + "/";
            var members = Subdirectory(source, folder);
            var child = location with { Folder = location.Folder + folder };
            foreach (var file in members.Files.Where(f => LibraryIndex.Metadata(f.Remote)))
            {
                if (files.Count >= 512 || file.Bytes > (32 << 20) - metadata ||
                    (metadata += file.Bytes) > policy.MaxMetadataBytes - headers)
                    throw new InvalidDataException("Too much pipeline metadata.");
                var data = await ReadDescriptionAsync(child.Resolve(revision, file.Remote), file, policy, ct);
                files.Add(folder + file.Remote, data);
            }
            if (!members.Files.Any(f => CaptureWeight(f.Remote))) continue;
            if (!files.ContainsKey(folder + "config.json") || members.Files.Any(f => f.Remote == "adapter_config.json"))
                throw new NotSupportedException("A component is missing its standalone configuration.");
            var selection = CaptureSource(members) ?? throw new NotSupportedException("Choose a single component checkpoint.");
            if ((metadata += selection.Remote.EndsWith(IndexSuffix, StringComparison.Ordinal) ? selection.Bytes : 0) >
                policy.MaxMetadataBytes - headers)
                throw new InvalidDataException("The weight directory exceeds the metadata limit.");
            var selected = await CaptureFilesAsync(child, members, selection, policy, ct);
            if (selected.Length == 0 || shards.Count + selected.Length > policy.MaxFiles ||
                selected.Sum(f => f.Bytes) > maxBytes - weights)
                throw new InvalidDataException("The components exceed the model size limit.");
            var group = await ReadSnapshotShardsAsync(child, members, selected, policy, metadata + headers, ct, shards.Count, role);
            foreach (var shard in group)
            {
                weights += shard.SourceBytes;
                headers += Math.Max(8 + shard.Header.LongLength, shard.MetadataBytes);
                if (headers > 32 << 20) throw new InvalidDataException("Too many parameter descriptions.");
                shards.Add(shard);
            }
        }
        if (shards.Select(s => s.Component).Distinct().Count() < 2)
            throw new NotSupportedException("A pipeline needs its component networks.");
        return new(location, source.Revision, source.License, "diffusers", index.Bytes, shards) { MetadataFiles = files };
    }
}
