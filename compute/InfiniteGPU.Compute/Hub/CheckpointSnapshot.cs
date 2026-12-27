using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Metadata for a trusted local library. A remote name is never a filename on this PC.</summary>
public sealed record SnapshotShard(string Alias, string Remote, long Bytes, byte[] Header, string? Component = null)
{
    public CaptureStorage? Storage { get; internal init; }
    public long SourceBytes => Storage?.SourceBytes ?? Bytes;
    internal long MetadataBytes => Storage?.MetadataBytes ?? Header.LongLength + sizeof(long);

    /// <summary>Stage only the approved dense directory under a locally generated name.</summary>
    public static void WriteHeaders(string folder, IReadOnlyList<SnapshotShard> shards, CancellationToken ct)
    {
        Span<byte> length = stackalloc byte[sizeof(long)];
        foreach (var shard in shards)
        {
            ct.ThrowIfCancellationRequested();
            string alias = shard.Alias;
            if (alias != "adapter-00000.safetensors" && (alias.Length != "state-00000.safetensors".Length ||
                !alias.StartsWith("state-", StringComparison.Ordinal) || !alias.EndsWith(".safetensors", StringComparison.Ordinal) ||
                alias.AsSpan(6, 5).ContainsAnyExceptInRange('0', '9')))
                throw new InvalidDataException("Invalid local checkpoint alias.");
            using var file = new FileStream(Path.Combine(folder, alias), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            BinaryPrimitives.WriteInt64LittleEndian(length, shard.Header.Length);
            file.Write(length);
            file.Write(shard.Header);
        }
    }
}
public sealed record SnapshotAdapter(string Repository, string Revision, string License, double Scale,
    string SourceFile, byte[] Configuration, SnapshotShard Shard)
{
    public string PinnedFile => $"{Repository}@{Revision}/{SourceFile}";
}

public sealed record CheckpointSnapshot(HubLocation Location, string Revision, string License,
    string Library, byte[] Configuration, IReadOnlyList<SnapshotShard> Shards)
{
    public IReadOnlyList<SnapshotAdapter> Adapters { get; init; } = [];
    public IReadOnlyDictionary<string, byte[]>? MetadataFiles { get; init; }
    public LibraryComponent? Component { get; init; }
    public ProcessorSnapshot? Processor { get; init; }
    public bool IsPipeline => Component == null && Shards.Count > 0 && Shards[0].Component != null;
    public IEnumerable<SnapshotShard> AllShards => Shards.Concat(Adapters.Select(a => a.Shard));

    public void WriteLibraryFiles(string directory)
    {
        Directory.CreateDirectory(directory);
        if (IsPipeline)
        {
            LibraryIndex.WritePipeline(this, directory);
            return;
        }
        if (Component == null && Library == "transformers" &&
            Processor?.Kind is InputProcessor.Text or InputProcessor.TextAndMedia &&
            MetadataFiles is { Count: 2 } && MetadataFiles.TryGetValue("config.json", out var modelConfig) &&
            modelConfig.AsSpan().SequenceEqual(Configuration) &&
            MetadataFiles.TryGetValue("generation_config.json", out var generation))
        {
            File.WriteAllBytes(Path.Combine(directory, "config.json"), Configuration);
            File.WriteAllBytes(Path.Combine(directory, "generation_config.json"), generation);
            return;
        }
        if (Component == null && MetadataFiles == null)
        {
            File.WriteAllBytes(Path.Combine(directory, "config.json"), Configuration);
            return;
        }
        if (Component == null || !LibraryIndex.SafeName(Component.Name) || MetadataFiles is not { Count: 2 } ||
            !MetadataFiles.TryGetValue(Component.Name + "/config.json", out var config) ||
            !config.AsSpan().SequenceEqual(Configuration))
            throw new InvalidDataException("Invalid component metadata.");
        string index = MetadataFiles.ContainsKey(LibraryIndex.Modular) ? LibraryIndex.Modular : LibraryIndex.Standard;
        if (!MetadataFiles.TryGetValue(index, out var data) || !LibraryIndex.Read(index, data).Components.Contains(Component))
            throw new InvalidDataException("The component is missing from this pinned pipeline.");
        File.WriteAllBytes(Path.Combine(directory, index), data);
        string folder = Directory.CreateDirectory(Path.Combine(directory, Component.Name)).FullName;
        File.WriteAllBytes(Path.Combine(folder, "config.json"), Configuration);
    }

    public HubGraph BindGraph(ReadOnlySpan<byte> graph)
    {
        if (graph.IsEmpty) throw new InvalidDataException("A graph is required.");
        string digest = Convert.ToHexStringLower(SHA256.HashData(graph));
        return new(Location.Repository, Revision, License, Location.Folder + HubGraph.CapturedFile(digest),
            graph.Length, digest)
        {
            Captured = true,
            WeightOrigins = Adapters.Count == 0 ? null : Adapters.Select(a => a.PinnedFile).ToArray(),
            Sources = AllShards.Select(file => new PipelineFile(Location.Folder + file.Remote, file.Alias, file.SourceBytes, null)).ToArray()
        };
    }
}

public sealed partial class HubClient
{
    /// <summary>Materialize a whole bounded checkpoint only for explicitly selected training.
    /// The immutable header pass checks the aggregate size before requesting any tensor data.</summary>
    public async Task<IReadOnlyDictionary<string, byte[]>> ReadTrainingWeightsAsync(
        CheckpointSnapshot snapshot, long maxBytes, CancellationToken ct)
    {
        long limit = Math.Min(maxBytes, 128L << 20);
        if (snapshot.Adapters.Count != 0 || !HubRevision.ValidName(snapshot.Location.Repository) ||
            !HubRevision.ValidCommit(snapshot.Revision) || snapshot.Shards.Count == 0 ||
            snapshot.Shards.Any(s => s.Bytes <= 8 || s.SourceBytes <= 0 ||
                !IsRepositoryPath(s.Remote) || !CaptureWeight(s.Remote) ||
                (s.Storage == null) != s.Remote.EndsWith(".safetensors", StringComparison.Ordinal)) ||
            snapshot.Shards.Sum(s => s.Bytes) > limit || snapshot.Shards.Sum(s => s.SourceBytes) > limit)
            throw new InvalidDataException("This training model exceeds the local capture budget.");
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["config.json"] = snapshot.Configuration };
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        int i = 0;
        foreach (var shard in snapshot.Shards)
        {
            ct.ThrowIfCancellationRequested();
            var address = snapshot.Location.Resolve(snapshot.Revision, shard.Remote);
            var bytes = await ReadFileAsync(address, (int)shard.SourceBytes, ct);
            if (shard.Storage != null)
            {
                using var input = new MemoryStream(bytes, writable: false);
                var file = new PipelineFile(shard.Remote, shard.Alias, shard.SourceBytes, null);
                var current = await ReadCaptureStorageAsync(address, file, shard.Remote, new(), 0, ct, input);
                if (current.LogicalBytes != shard.Bytes || !current.Header.AsSpan().SequenceEqual(shard.Header))
                    throw new InvalidDataException("Checkpoint directory changed.");
                bytes = current.Materialize(bytes, ct);
            }
            if (bytes.Length != shard.Bytes || BinaryPrimitives.ReadInt64LittleEndian(bytes) != shard.Header.Length ||
                !bytes.AsSpan(8).StartsWith(shard.Header)) throw new InvalidDataException("Checkpoint header changed.");
            string name = snapshot.Shards.Count == 1 ? "model.safetensors" :
                FormattableString.Invariant($"model-{++i:00000}-of-{snapshot.Shards.Count:00000}.safetensors");
            files.Add(name, bytes);
            if (snapshot.Shards.Count > 1)
            {
                var tensors = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
                SafeTensorArchive.ParseHeader(tensors, name, shard.Header, shard.Bytes);
                foreach (string key in tensors.Keys)
                    if (!index.TryAdd(key, name)) throw new InvalidDataException("Repeated training parameter.");
            }
        }
        if (index.Count > 0)
        {
            long payload = snapshot.Shards.Sum(s => s.Bytes - sizeof(long) - s.Header.Length);
            files.Add("model.safetensors.index.json", JsonSerializer.SerializeToUtf8Bytes(
                new { metadata = new { total_size = payload }, weight_map = index }));
        }
        return files;
    }

    /// <summary>Resolve only library configuration and validated tensor directories. No model code or weights.</summary>
    public async Task<CheckpointSnapshot> SnapshotAsync(string model, string revision, long maxBytes,
        CancellationToken ct, HubReadPolicy? policy = null, bool includeLibraryIndex = false,
        InputProcessor? processorKind = null, bool includeGeneration = false)
    {
        var location = HubLocation.Parse(model);
        if (location.Checkpoint != null && !IsProgramFile(location.Checkpoint) ||
            !HubRevision.ValidCommit(revision) || maxBytes <= 0)
            throw new ArgumentException("Select a model folder at an immutable revision.");
        policy ??= new();
        var root = await ReadRepositoryAsync(location.Repository, revision, policy, ct);
        var manifest = location.Folder.Length == 0 ? root : Subdirectory(root, location.Folder);
        var configuration = manifest.Files.SingleOrDefault(f => f.Remote == "config.json");
        if (configuration == null || !manifest.Files.Any(f => CaptureWeight(f.Remote)) ||
            manifest.IsAdapter || manifest.Files.Any(f => f.Remote == "adapter_config.json"))
            throw new NotSupportedException("A complete library configuration and a tensor checkpoint are required.");
        if (configuration.Bytes <= 0 || configuration.Bytes > Math.Min(policy.MaxMetadataBytes, 4 << 20))
            throw new InvalidDataException("This configuration is empty or exceeds the metadata limit.");

        var selection = location.Checkpoint is { } selected
            ? manifest.Files.SingleOrDefault(f => f.Remote == selected) : CaptureSource(manifest);
        if (selection == null && location.Checkpoint != null)
            throw new InvalidDataException("Unknown checkpoint at this revision.");
        if (selection == null) throw new NotSupportedException("Choose a complete checkpoint or its weight index.");
        long indexBytes = selection.Remote.EndsWith(IndexSuffix, StringComparison.Ordinal) ? selection.Bytes : 0;
        if (indexBytes > policy.MaxMetadataBytes - configuration.Bytes)
            throw new InvalidDataException("This checkpoint exceeds the metadata limit.");
        location = location with { Checkpoint = null };
        var files = await CaptureFilesAsync(location, manifest, selection, policy, ct);
        if (files.Length == 0 || files.Length > policy.MaxFiles || files.Sum(f => f.Bytes) > maxBytes)
            throw new InvalidDataException("The selected checkpoint exceeds the model limit.");
        var config = await ReadDescriptionAsync(location.Resolve(manifest.Revision, configuration.Remote),
            configuration, policy, ct);
        using var description = JsonDocument.Parse(config);
        if (description.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Invalid model configuration.");
        var library = DeclaredLibrary(description.RootElement);

        LibraryIndex? index = null;
        LibraryComponent? component = null;
        if (includeLibraryIndex && location.Folder.Length != 0)
        {
            string path = location.Folder.TrimEnd('/');
            int slash = path.LastIndexOf('/');
            var parent = location with { Folder = path[..(slash + 1)] };
            index = await ReadLibraryIndexAsync(parent, slash < 0 ? root : Subdirectory(root, parent.Folder), policy, ct);
            if (index != null)
            {
                component = index.Components.SingleOrDefault(c => c.Name == path[(slash + 1)..])
                    ?? throw new NotSupportedException("The selected folder is not a trusted library component.");
                library = "diffusers";
            }
        }
        if (library == null)
            throw new NotSupportedException("Choose a local architecture or an ONNX export for these weights.");
        long metadata = indexBytes + config.Length + (index?.Bytes.Length ?? 0);
        if (processorKind != null && library != "transformers")
            throw new NotSupportedException("This input requires a standalone Transformers model.");
        Dictionary<string, byte[]>? generated = null;
        if (includeGeneration)
        {
            if (processorKind is not (InputProcessor.Text or InputProcessor.TextAndMedia))
                throw new InvalidDataException("Text generation requires a pinned tokenizer.");
            if (manifest.Files.SingleOrDefault(f => f.Remote == "generation_config.json") is { } settings)
            {
                if (settings.Bytes is < 1 or > 1048576 || settings.Bytes > policy.MaxMetadataBytes - metadata)
                    throw new InvalidDataException("Oversized generation metadata.");
                var bytes = await ReadDescriptionAsync(location.Resolve(manifest.Revision, settings.Remote), settings, policy, ct);
                using var data = JsonDocument.Parse(bytes);
                if (data.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Invalid generation configuration.");
                generated = new(StringComparer.Ordinal) { ["config.json"] = config, [settings.Remote] = bytes };
                metadata += bytes.Length;
            }
        }
        var processor = processorKind is { } kind
            ? await ReadProcessorAsync(location, manifest, policy, metadata, kind, ct) : null;
        var shards = await ReadSnapshotShardsAsync(location, manifest, files, policy,
            metadata + (processor?.Bytes ?? 0), ct);
        return new(location, manifest.Revision, manifest.License, library, config, shards)
        {
            Component = component,
            Processor = processor,
            MetadataFiles = index == null ? generated : new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                [index.File] = index.Bytes,
                [component!.Name + "/config.json"] = config
            }
        };
    }

    private async Task<byte[]> ReadStateHeaderAsync(Uri address, long fileBytes, HubReadPolicy policy,
        long consumed, CancellationToken ct)
    {
        var prefix = new byte[sizeof(long)];
        if (fileBytes < 10 || consumed > policy.MaxMetadataBytes - prefix.Length)
            throw new InvalidDataException("Invalid checkpoint length or metadata budget.");
        await ReadRangeAsync(address, 0, prefix, fileBytes, ct);
        long length = BinaryPrimitives.ReadInt64LittleEndian(prefix);
        if (length < 2 || length > policy.MaxHeaderBytes || length > fileBytes - prefix.Length ||
            length > policy.MaxMetadataBytes - consumed - prefix.Length)
            throw new InvalidDataException("External weight headers exceed the metadata budget.");
        var header = GC.AllocateUninitializedArray<byte>((int)length);
        await ReadRangeAsync(address, prefix.Length, header, fileBytes, ct);
        return header;
    }
}
