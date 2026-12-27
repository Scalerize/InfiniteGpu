using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    public static bool IsGraphPath(string name) =>
        IsRepositoryPath(name) && name.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase);

    private async Task<(PipelineBundle Bundle, Dictionary<string, string> Paths)> GraphFilesAsync(
        HubGraph graph, IEnumerable<string> locations, bool bindCheckpoint, long maxBytes,
        CancellationToken ct, HubReadPolicy policy)
    {
        if (!HubRevision.ValidCommit(graph.Revision) || !IsGraphPath(graph.File))
            throw new InvalidDataException("A pinned ONNX export is required.");
        if (!HubGraph.ValidOrigins(graph.Captured, graph.WeightOrigins) ||
            graph.Captured && (bindCheckpoint || !HubGraph.IsCapture(graph.File, graph.Digest)))
            throw new InvalidDataException("Invalid captured graph identity.");
        string folder = graph.File[..(graph.File.LastIndexOf('/') + 1)];
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string location in locations)
        {
            if (!IsRepositoryPath(location) || folder + location == graph.File ||
                graph.Captured && !CaptureWeight(location))
                throw new InvalidDataException("External weights must be relative to the selected ONNX export.");
            paths.TryAdd(folder + location, location);
            if (paths.Count > policy.MaxFiles) throw new InvalidDataException("Too many external graph files.");
        }
        if (paths.Count == 0 && !bindCheckpoint)
            return (new(graph.Repository, graph.Revision, "", "onnx", "", []), paths);
        var manifest = await ReadRepositoryAsync(graph.Repository, graph.Revision, policy, ct);
        // A captured graph lives in the requester's blob. Its own digest and every named
        // tensor range are verified separately before partitioning.
        if (!graph.Captured && !manifest.Files.Any(f => f.Remote == graph.File && f.Bytes == graph.Bytes && f.Digest == graph.Digest))
            throw new InvalidDataException("The graph no longer matches the repository manifest.");
        if (bindCheckpoint)
        {
            var shards = await SelectWeightsAsync(graph.Repository, manifest, [], policy, ct);
            if (shards.Length == 0 || shards.Any(f => !f.Remote.EndsWith(".safetensors", StringComparison.Ordinal)))
                throw new NotSupportedException("The graph needs a SafeTensors checkpoint with matching names.");
            foreach (var file in shards) paths.TryAdd(file.Remote, "");
        }

        var files = manifest.Files.Where(f => paths.ContainsKey(f.Remote)).ToArray();
        if (graph.WeightOrigins is { } origins)
        {
            var combined = new List<PipelineFile>(files);
            for (int i = 0; i < origins.Length; i++)
            {
                string path = folder + HubGraph.OriginPath(i);
                // A stage may only need one component. Never fetch the others.
                if (!paths.ContainsKey(path)) continue;
                var origin = ComponentSource.Weight(origins[i]) ?? throw new InvalidDataException("Invalid checkpoint source.");
                var remote = await ReadRepositoryAsync(origin.Repository, origin.Revision, policy, ct);
                var weight = remote.Files.SingleOrDefault(f => f.Remote == origin.File)
                    ?? throw new InvalidDataException("Missing pinned adapter weights.");
                combined.Add(weight with { Remote = path, Component = origin });
            }
            files = [.. combined];
        }
        if (files.Length != paths.Count || files.Select(f => f.Remote).Distinct(StringComparer.Ordinal).Count() != paths.Count)
            throw new InvalidDataException("A required ONNX weight file is missing at this revision.");
        if (files.Length > policy.MaxFiles || files.Sum(f => f.Bytes) > maxBytes)
            throw new InvalidDataException("External weights exceed the configured model size or file count.");

        return (new(graph.Repository, graph.Revision, manifest.Tag, "onnx", manifest.License, files), paths);
    }

    /// <summary>Bind only objects listed at the graph's immutable revision. Repository paths never reach local file IO.</summary>
    public async Task<IReadOnlyList<GraphWeightFile>> DownloadGraphWeightsAsync(HubGraph graph,
        IEnumerable<string> locations, bool bindCheckpoint, string scratch, long maxBytes, CancellationToken ct,
        HubReadPolicy? policy = null)
    {
        policy ??= new();
        var (bundle, paths) = await GraphFilesAsync(graph, locations, bindCheckpoint, maxBytes, ct, policy);
        var files = bundle.Files;
        var assets = new GraphWeightFile[files.Count];
        long metadata = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, files.Count),
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 2 }, async (i, token) =>
            {
                var file = files[i];
                string local = Path.Combine(scratch, $"graph-{i}.weights");
                await DownloadShardAsync(bundle, file, local, token);
                Dictionary<string, WeightSlice>? tensors = null;
                GraphStorage? mapping = null;
                if (file.Remote.EndsWith(".safetensors", StringComparison.Ordinal))
                {
                    tensors = new(StringComparer.Ordinal);
                    long bytes = SafeTensorArchive.ReadShard(tensors, local, policy.MaxHeaderBytes);
                    if (Interlocked.Add(ref metadata, bytes) > policy.MaxMetadataBytes)
                        throw new InvalidDataException("External weight headers exceed the configured metadata budget.");
                }
                else if (graph.Captured)
                {
                    await using var content = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read,
                        4096, FileOptions.Asynchronous | FileOptions.RandomAccess);
                    var storage = await ReadCaptureStorageAsync(Address(bundle, file), file, local,
                        policy, Interlocked.Read(ref metadata), token, content);
                    if (Interlocked.Add(ref metadata, storage.MetadataBytes) > policy.MaxMetadataBytes)
                        throw new InvalidDataException("External weight headers exceed the configured metadata budget.");
                    tensors = new(storage.Physical, StringComparer.Ordinal);
                    mapping = storage.Storage;
                }
                assets[i] = new(paths[file.Remote], local, file.Bytes, tensors) { Storage = mapping };
            });
        return assets;
    }
}
