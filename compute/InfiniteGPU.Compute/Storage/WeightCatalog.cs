using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Storage;

public sealed record WeightDescriptor(string Name, string DType, long[] Dimensions, long Bytes, string Sha256)
{
    public WeightSlice Slice(string path) => new(Name, path, 0, Bytes, DType, Dimensions);
    public static bool ValidKey(string key) => key is { Length: 64 } && key.All(x => x is >= '0' and <= '9' or >= 'A' and <= 'F');
}

public sealed record WeightManifest(StageDefinition Definition, WeightDescriptor[] Weights)
{
    public long DistinctBytes => Weights.DistinctBy(x => x.Sha256).Sum(x => x.Bytes);
    public void Validate(long memoryBytes, long storageBytes)
    {
        Definition.Validate(memoryBytes);
        var expected = WeightLayout.ForStage(Definition.Config.Shape, Definition.Layers, Definition.Workload.ReturnToEmbedding);
        var supplied = Weights.ToDictionary(x => x.Name, StringComparer.Ordinal);
        foreach (var shape in expected)
        {
            if (!supplied.Remove(shape.Name, out var item) || !WeightDescriptor.ValidKey(item.Sha256))
                throw new InvalidDataException("Missing or invalid weight.");
            item.Slice(string.Empty).Validate(shape);
        }
        if (supplied.Count != 0 || Weights.GroupBy(x => x.Sha256).Any(g => g.Any(x => x.Bytes != g.First().Bytes)))
            throw new InvalidDataException("Unrequested or inconsistent weight.");
        if (DistinctBytes > storageBytes) throw new IOException("Not enough disk cache for this stage.");
    }
}

/// <summary>One streaming pass per archive. Reused tensor digests can be served by any verified replica.</summary>
public sealed class WeightCatalog
{
    private readonly Dictionary<string, WeightDescriptor> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WeightSlice> _byHash = new(StringComparer.Ordinal);
    public long UniqueBytes => _byHash.Values.Sum(x => x.Length);

    // Hash the logical tensor inventory, independent of file names, shard boundaries,
    // process count or byte offsets. Each descriptor includes its data SHA-256.
    public string BaseSha256()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("InfiniteGPU.LoRA.Base.v1"u8);
        Span<byte> size = stackalloc byte[sizeof(int)];
        foreach (var descriptor in _byName.Values.OrderBy(w => w.Name, StringComparer.Ordinal))
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(descriptor);
            BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
            hash.AppendData(size);
            hash.AppendData(bytes);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static async Task<WeightCatalog> BuildAsync(IWeights source, TransformerShape shape, CancellationToken ct)
    {
        var result = new WeightCatalog();
        var ordered = WeightLayout.ForStage(shape, new(0, shape.Layers), false)
            .Select(expected =>
            {
                var slice = source.Resolve(expected.Name);
                slice.Validate(expected);
                return slice;
            }).OrderBy(w => w.File, StringComparer.Ordinal).ThenBy(w => w.Offset);
        foreach (var file in ordered.GroupBy(w => w.File, StringComparer.Ordinal))
        {
            await using var stream = new FileStream(file.Key, FileMode.Open, FileAccess.Read, FileShare.Read,
                1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            foreach (var slice in file)
            {
                ct.ThrowIfCancellationRequested();
                stream.Position = slice.Offset;
                var hash = await HashRangeAsync(stream, slice.Length, ct);
                result._byName.Add(slice.Name, new(slice.Name, slice.DType, slice.Dimensions, slice.Length, hash));
                result._byHash.TryAdd(hash, slice);
            }
        }
        return result;
    }

    private static async Task<string> HashRangeAsync(Stream source, long length, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(1024 * 1024, length));
        try
        {
            while (length > 0)
            {
                int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(length, buffer.Length)), ct);
                if (read == 0) throw new EndOfStreamException("Truncated tensor.");
                sha.AppendData(buffer.AsSpan(0, read));
                length -= read;
            }
            return Convert.ToHexString(sha.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    public WeightSlice Resolve(string digest) => _byHash.TryGetValue(digest, out var item)
        ? item : throw new InvalidDataException("Requested tensor not in current model.");

    public WeightManifest ForStage(StageDefinition definition) =>
        new(definition, WeightLayout.ForStage(definition.Config.Shape, definition.Layers, definition.Workload.ReturnToEmbedding)
            .Select(x => _byName[x.Name]).ToArray());
}
