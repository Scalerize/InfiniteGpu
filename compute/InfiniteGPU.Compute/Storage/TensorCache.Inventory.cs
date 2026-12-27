using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Storage;

public sealed record CachedLayerRange(string Repository, string Commit, LayerRange Layers, long StoredBytes)
{
    public bool RequiresTensorProtocol { get; init; }
}

public sealed partial class TensorCache
{
    // Public, immutable model identity and geometry only. Prompts, results and adapters never
    // enter this catalogue. The actual tensor names and digests stay in the existing .index.
    private sealed record ProviderModel(string Repository, string Commit, TransformerShape Shape, int WeightBytes,
        TensorSlice? Slice = null, bool WideTorch = false);
    private const int InventoryLimit = 64;
    private const int InventoryFileLimit = ClusterProtocol.ControlBytes;
    private const int ModelIndexLimit = 16 << 20;
    private const int InventoryReadLimit = 32 << 20;

    public static string ProviderRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfiniteGPU", "Weights", "provider");

    // Both compact pipelines and named tensors cached before the ZIP64 offset fix
    // can contain bytes from the descriptor. Keep unrelated archives and tokenizers warm.
    private const string WideTorchVersion = "torch-zip64-v2";

    private static string ModelKey(HubRevision revision, TensorSlice? slice = null) =>
        ModelKey(revision.Repository, revision.Commit, slice, revision.RequiresZip64Reader);

    private static string ModelKey(string repository, string commit, TensorSlice? slice = null, bool wideTorch = false)
    {
        // Independent indices prevent a slice from replacing a full tensor or a
        // different interval of identical size. Other ranks may move or change
        // count without changing the bytes of this particular interval.
        string key = slice is not { } s ? $"{repository}@{commit}" : FormattableString.Invariant(
            $"{repository}@{commit}\0rank/{s.Index == 0}/{s.FirstHead}/{s.Heads}/{s.FirstKeyValueHead}/{s.KeyValueHeads}/{s.FirstNeuron}/{s.Neurons}");
        if (slice is { TokenCount: > 0 }) key += FormattableString.Invariant($"/{slice.FirstToken}/{slice.TokenCount}");
        if (wideTorch) key += "\0" + WideTorchVersion;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    private void RecordProviderModel(HubRevision revision, TensorSlice? slice)
    {
        string final = Path.Combine(_directory, ModelKey(revision.Repository, revision.Commit, slice) + ".provider");
        string temporary = final + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            var model = new ProviderModel(revision.Repository, revision.Commit, revision.Config.Shape,
                revision.Config.SourceWeightBytes, slice, revision.RequiresZip64Reader);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, model);
            File.Move(temporary, final, overwrite: true);
            foreach (var old in Profiles(new DirectoryInfo(_directory)).Skip(InventoryLimit))
                old.Delete();
        }
        catch (Exception e) when (IsCacheMiss(e))
        {
            // Cache affinity must not interrupt a successfully verified download.
            try { File.Delete(temporary); } catch (Exception failure) when (IsCacheMiss(failure)) { }
        }
    }

    /// <summary>
    /// Read placement hints after a provider restart, a job or an eviction. Does not read model
    /// contents. Size checks exclude incomplete layers here. FetchAsync always verifies SHA-256
    /// again before loading any weight, even when every reported layer matches.
    /// </summary>
    public static IReadOnlyList<CachedLayerRange> ProviderInventory(string directory, int maxModels = 32,
        CancellationToken ct = default)
    {
        if (maxModels is < 1 or > InventoryLimit) throw new ArgumentOutOfRangeException(nameof(maxModels));
        var result = new List<CachedLayerRange>();
        try
        {
            var root = new DirectoryInfo(directory);
            if (!root.Exists || !Regular(root)) return result;
            var files = Profiles(root).Take(InventoryLimit).ToArray();
            if (files.Length == 0) return result;
            var tensors = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var file in root.EnumerateFiles("*.tensor"))
            {
                ct.ThrowIfCancellationRequested();
                if (tensors.Count >= 131072) break;
                var hash = Path.GetFileNameWithoutExtension(file.Name);
                if (Regular(file) && WeightDescriptor.ValidKey(hash)) tensors[hash] = file.Length;
            }
            long budget = InventoryReadLimit;
            foreach (var profile in files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (profile.Length is <= 0 or > InventoryFileLimit || profile.Length > budget) continue;
                    budget -= profile.Length;
                    var model = ReadFile<ProviderModel>(profile, InventoryFileLimit);
                    if (model is not { Shape: not null, WeightBytes: 2 or 4 } ||
                        !HubLocation.Valid(model.Repository) || !HubRevision.ValidCommit(model.Commit)) continue;
                    string key = ModelKey(model.Repository, model.Commit, model.Slice);
                    if (key != Path.GetFileNameWithoutExtension(profile.Name)) continue;
                    model.Shape.Validate();
                    if (model.WideTorch) key = ModelKey(model.Repository, model.Commit, model.Slice, true);
                    var index = new FileInfo(Path.Combine(root.FullName, key + ".index"));
                    if (!index.Exists || !Regular(index) || index.Length is <= 0 or > ModelIndexLimit ||
                        index.Length > budget) continue;
                    budget -= index.Length;
                    var digests = ReadFile<Dictionary<string, string>>(index, ModelIndexLimit);
                    if (digests == null || digests.Count > 65536) continue;
                    if (LargestRun(model, digests, tensors, ct) is { } known) result.Add(known);
                    if (result.Count >= maxModels) break;
                }
                catch (Exception e) when (IsCacheMiss(e)) { }
            }
        }
        catch (Exception e) when (IsCacheMiss(e)) { }
        return result;
    }

    private static IEnumerable<FileInfo> Profiles(DirectoryInfo directory) =>
        directory.EnumerateFiles("*.provider").Where(f => Regular(f) &&
            WeightDescriptor.ValidKey(Path.GetFileNameWithoutExtension(f.Name)))
            .OrderByDescending(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.Ordinal);

    private static bool Regular(FileSystemInfo entry) => (entry.Attributes & FileAttributes.ReparsePoint) == 0;

    private static bool IsCacheMiss(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or JsonException or OverflowException or NotSupportedException;

    private static T? ReadFile<T>(FileInfo file, long limit)
    {
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return stream.Length > limit ? default : JsonSerializer.Deserialize<T>(stream);
    }

    // One contiguous range per public revision is enough for the current placement contract.
    // Include both endpoint tensors in eligibility. Adjacent successful leases can form one
    // larger range. A missing tensor breaks the run, without hiding other complete layers.
    private static CachedLayerRange? LargestRun(ProviderModel model, Dictionary<string, string> digests,
        Dictionary<string, long> tensors, CancellationToken ct)
    {
        if (model.Slice != null)
        {
            // A horizontal assignment spans all layers. Only advertise a complete
            // rank, including its leader-only weights and all normalization terms.
            var rank = new LayerRange(0, model.Shape.Layers) { Slice = model.Slice };
            long total = 0;
            foreach (var tensor in WeightLayout.ForStage(model.Shape, rank, false))
            {
                ct.ThrowIfCancellationRequested();
                long expected = tensor.StorageBytes(model.WeightBytes);
                if (!digests.TryGetValue(tensor.Name, out var digest) || !WeightDescriptor.ValidKey(digest) ||
                    !tensors.TryGetValue(digest, out long length) || length != expected)
                    return null;
                total = checked(total + expected);
            }
            return total > 0 ? new(model.Repository, model.Commit, rank, total) : null;
        }

        long best = 0, current = 0;
        int start = 0;
        LayerRange range = default;
        for (int layer = 0; layer < model.Shape.Layers; layer++)
        {
            ct.ThrowIfCancellationRequested();
            long bytes = 0;
            foreach (var tensor in WeightLayout.ForStage(model.Shape, new(layer, 1), model.Shape.Tied))
            {
                long expected = tensor.StorageBytes(model.WeightBytes);
                if (!digests.TryGetValue(tensor.Name, out var digest) || !WeightDescriptor.ValidKey(digest) ||
                    !tensors.TryGetValue(digest, out long length) || length != expected)
                {
                    bytes = 0;
                    break;
                }
                bytes += expected;
            }
            if (bytes == 0)
            {
                start = layer + 1;
                current = 0;
                continue;
            }
            current += bytes;
            if (current <= best) continue;
            best = current;
            range = new(start, layer + 1 - start);
        }
        return best == 0 ? null : new(model.Repository, model.Commit, range, best)
            { RequiresTensorProtocol = model.Shape.RequiresTensorProtocol };
    }
}
