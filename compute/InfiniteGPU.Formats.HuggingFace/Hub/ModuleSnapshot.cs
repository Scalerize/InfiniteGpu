using System.Text.Json;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    /// <summary>A caller-approved local architecture supplies the program. Only the exact
    /// checkpoint chosen by the user supplies data. Never load a remote implementation.</summary>
    public async Task<CheckpointSnapshot> SnapshotForModuleAsync(string model, string revision, string file,
        ReadOnlyMemory<byte> code, long maxBytes, CancellationToken ct, HubReadPolicy? policy = null)
    {
        policy ??= new();
        var location = HubLocation.Parse(model);
        if (location.Checkpoint != null || !HubRevision.ValidCommit(revision) || !IsProgramFile(file) ||
            code.Length is < 1 or > 1 << 20 || maxBytes < 1)
            throw new InvalidDataException("A local module and a pinned tensor file or index are required.");
        int slash = file.LastIndexOf('/');
        location = location with { Folder = location.Folder + file[..(slash + 1)] };
        string name = file[(slash + 1)..];
        var root = await ReadRepositoryAsync(location.Repository, revision, policy, ct);
        var source = location.Folder.Length == 0 ? root : Subdirectory(root, location.Folder);
        var item = source.Files.SingleOrDefault(f => f.Remote == name)
            ?? throw new InvalidDataException("Unknown checkpoint at this revision.");
        var selected = await CaptureFilesAsync(location, source, item, policy, ct);
        long metadata = name.EndsWith(IndexSuffix, StringComparison.Ordinal) ? item.Bytes : 0;
        if (selected.Length > policy.MaxFiles || selected.Sum(s => s.Bytes) > maxBytes)
            throw new InvalidDataException("The selected checkpoint exceeds the model limit.");
        var shards = await ReadSnapshotShardsAsync(location, source, selected, policy, metadata, ct);
        return new(location, source.Revision, source.License, "module", [], shards)
        {
            MetadataFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["module"] = code.ToArray() }
        };
    }

    private static PipelineFile? SnapshotIndex(PublicRepository manifest)
    {
        if (manifest.Files.Any(f => f.Remote == "model.safetensors")) return null;
        var indexes = manifest.Files.Where(f => IsRepositoryPath(f.Remote) && !f.Remote.Contains('/') &&
            f.Remote.EndsWith(".safetensors.index.json", StringComparison.Ordinal)).ToArray();
        return indexes.SingleOrDefault(f => f.Remote == "model.safetensors.index.json")
            ?? (indexes.Length == 1 ? indexes[0] : null);
    }

    private async Task<PipelineFile[]> IndexedWeightsAsync(string repository, PublicRepository manifest,
        PipelineFile[] candidates, PipelineFile index, HubReadPolicy policy, CancellationToken ct)
    {
        if (index.Bytes > policy.MaxMetadataBytes) throw new InvalidDataException("Model index exceeds metadata policy.");
        var uri = HubLocation.Parse(repository).Resolve(manifest.Revision, index.Remote);
        using var json = JsonDocument.Parse(await ReadDescriptionAsync(uri, index, policy, ct));
        if (!json.RootElement.TryGetProperty("weight_map", out var map) || map.ValueKind != JsonValueKind.Object)
            throw new NotSupportedException(TensorProgram.Incomplete);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in map.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.String) throw new NotSupportedException(TensorProgram.Incomplete);
            if (keys.Count >= 131072 || entry.Name.Length is 0 or > 1024 || !keys.Add(entry.Name) ||
                entry.Value.GetString() is not { } path || !IsRepositoryPath(path))
                throw new InvalidDataException("Invalid checkpoint weight map.");
            names.Add(path);
            if (names.Count > policy.MaxFiles) throw new InvalidDataException("Invalid checkpoint file count.");
        }
        if (names.Count < 1 || names.Count > policy.MaxFiles)
            throw new InvalidDataException("Invalid checkpoint file count.");
        var shards = candidates.Where(f => names.Contains(f.Remote)).OrderBy(f => f.Remote, StringComparer.Ordinal).ToArray();
        if (shards.Length != names.Count) throw new NotSupportedException(TensorProgram.Incomplete);
        return shards.Select((file, i) => file with
        {
            Name = shards.Length == 1 ? "model.safetensors" :
                FormattableString.Invariant($"model-{i + 1:00000}-of-{shards.Length:00000}.safetensors")
        }).ToArray();
    }

    private async Task<SnapshotShard[]> ReadSnapshotShardsAsync(HubLocation location, PublicRepository manifest,
        PipelineFile[] files, HubReadPolicy policy, long metadata, CancellationToken ct, int first = 0, string? role = null)
    {
        var tensors = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
        GgufVolume[]? volumes = null;
        if (files.Length > 1 && GgufWeight(files[0].Remote))
        {
            long charged = metadata;
            volumes = new GgufVolume[files.Length];
            for (int i = 0; i < files.Length; i++)
            {
                if (!GgufWeight(files[i].Remote) || charged >= policy.MaxMetadataBytes) throw GgufHeader.Invalid();
                var header = await GgufDirectoryAsync(location.Resolve(manifest.Revision, files[i].Remote), files[i].Bytes,
                    policy with { MaxMetadataBytes = policy.MaxMetadataBytes - (int)charged }, false, ct);
                volumes[i] = new(files[i].Remote, header);
                charged += header.DataOffset;
            }
            GgufArchive.Collect(volumes);
            // A standalone tokenizer volume supplies no tensor to the exporter.
            if (volumes[0].Header.Tensors.Count == 0)
            {
                metadata += volumes[0].Header.DataOffset;
                volumes = volumes[1..];
                files = files[1..];
            }
        }
        var shards = new SnapshotShard[files.Length];
        for (int i = 0; i < files.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var file = files[i];
            string alias = FormattableString.Invariant($"state-{first + i:00000}.safetensors");
            var address = location.Resolve(manifest.Revision, file.Remote);
            string path = role == null ? file.Remote : role + "/" + file.Remote;
            if (file.Remote.EndsWith(".safetensors", StringComparison.Ordinal))
            {
                var header = await ReadStateHeaderAsync(address, file.Bytes, policy, metadata, ct);
                metadata += header.Length + sizeof(long);
                SafeTensorArchive.ParseHeader(tensors, alias, header, file.Bytes);
                shards[i] = new(alias, path, file.Bytes, header, role);
            }
            else
            {
                var storage = await ReadCaptureStorageAsync(address, file, path, policy, metadata, ct,
                    directory: volumes?[i].Header);
                metadata += Math.Max(storage.MetadataBytes, storage.Header.LongLength + sizeof(long));
                if (metadata > policy.MaxMetadataBytes)
                    throw new InvalidDataException("Checkpoint directory exceeds the metadata limit.");
                foreach (var (name, tensor) in storage.Logical)
                    if (!tensors.TryAdd(name, tensor)) throw new InvalidDataException("Duplicate state across shards.");
                shards[i] = new(alias, path, storage.LogicalBytes, storage.Header, role) { Storage = storage };
            }
        }
        if (tensors.Count == 0) throw new InvalidDataException("The checkpoint contains no parameters.");
        return shards;
    }
}
