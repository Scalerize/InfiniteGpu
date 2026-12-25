using System.Buffers.Binary;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace InfiniteGPU.Compute.Models;

public sealed record WeightSlice(string Name, string File, long Offset, long Length, string DType, long[] Dimensions)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public GgmlType? Ggml { get; internal init; }

    // Present only in a provider's remote manifest. Staged weights are always in native tensor order.
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal TensorSource? SourceLayout { get; init; }

    // Quantization overrides use the original joined name before logical projection.
    internal string? PackingModule { get; init; }

    // A stored ZIP record can be coalesced with the preceding payload only across container metadata.
    internal long PreviousPayloadEnd { get; init; } = -1;

    public void Validate(TensorShape shape)
    {
        if (shape.Name != Name || !shape.Dimensions.AsSpan().SequenceEqual(Dimensions) ||
            (shape.StorageType != null ? DType != shape.StorageType : DType is not ("F32" or "F16" or "BF16")) ||
            shape.StorageBytes(DType == "F32" ? 4 : 2) != Length)
            throw new InvalidDataException($"Missing or incompatible model tensor {shape.Name}.");
    }
}

public interface IWeights
{
    WeightSlice Resolve(string name);
}

/// <summary>Reads headers, never deserializes Python code, and never opens a path supplied by a remote peer.</summary>
public sealed partial class SafeTensorArchive : IWeights
{
    internal const int MaxHeaderBytes = 32 * 1024 * 1024;
    private readonly Dictionary<string, WeightSlice> _index = new(StringComparer.Ordinal);

    [GeneratedRegex(@"\A[a-zA-Z0-9_-][a-zA-Z0-9._-]{0,180}\.safetensors\z", RegexOptions.CultureInvariant)]
    private static partial Regex LocalShard();
    public static bool IsShardName(string name) => LocalShard().IsMatch(name);

    public IReadOnlyCollection<WeightSlice> Tensors => _index.Values;
    public bool Contains(string name) => _index.ContainsKey(name);

    private SafeTensorArchive() { }

    internal static SafeTensorArchive ReadPhase(string directory, TensorShape[] expected)
    {
        var archive = new SafeTensorArchive();
        string path = Path.Combine(directory, WeightPhasePlan.FileName);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("A weight phase must be a regular file.");
        archive.LoadShard(path, MaxHeaderBytes);
        if (archive._index.Count != expected.Length) throw new InvalidDataException("Incomplete weight phase.");
        foreach (var shape in expected)
            archive.Resolve(shape.Name).Validate(shape);
        return archive;
    }

    /// <summary>A read-only subset of the validated index. No files are opened and no
    /// tensor data is copied. A later lookup outside this subset fails as a missing key.</summary>
    public SafeTensorArchive Select(Predicate<string> include)
    {
        ArgumentNullException.ThrowIfNull(include);
        var result = new SafeTensorArchive();
        foreach (var (name, tensor) in _index)
            if (include(name)) result._index.Add(name, tensor);
        return result;
    }

    public SafeTensorArchive(string directory, int maxHeaderBytes = MaxHeaderBytes, int maxFiles = 8192)
    {
        directory = Path.GetFullPath(directory);
        var index = Path.Combine(directory, "model.safetensors.index.json");
        if (!File.Exists(index))
        {
            LoadShard(Path.Combine(directory, "model.safetensors"), maxHeaderBytes);
            JoinedProjections.ExpandLocal(_index, directory, maxHeaderBytes);
            return;
        }

        using var stream = File.OpenRead(index);
        if (stream.Length > maxHeaderBytes) throw new InvalidDataException("Oversized SafeTensors index.");
        using var document = JsonDocument.Parse(stream);
        var map = document.RootElement.GetProperty("weight_map");
        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in map.EnumerateObject())
        {
            var file = item.Value.GetString() ?? string.Empty;
            if (!LocalShard().IsMatch(file)) throw new InvalidDataException("Invalid SafeTensors shard name.");
            if (files.Add(file))
            {
                if (files.Count > maxFiles) throw new InvalidDataException("Too many SafeTensors shards.");
                LoadShard(Path.Combine(directory, file), maxHeaderBytes);
            }
            if (!string.Equals(Path.GetFileName(Resolve(item.Name).File), file, StringComparison.Ordinal))
                throw new InvalidDataException("SafeTensors index does not match the shard.");
        }
        JoinedProjections.ExpandLocal(_index, directory, maxHeaderBytes);
    }

    public WeightSlice Resolve(string name) => _index.TryGetValue(name, out var value)
        ? value : throw new InvalidDataException($"Missing model tensor {name}.");

    private void LoadShard(string path, int maxHeaderBytes) => ReadShard(_index, path, maxHeaderBytes);

    internal static long ReadShard(Dictionary<string, WeightSlice> index, string path, int maxHeaderBytes)
    {
        using var file = File.OpenRead(path);
        Span<byte> size = stackalloc byte[8];
        file.ReadExactly(size);
        var count = BinaryPrimitives.ReadUInt64LittleEndian(size);
        if (count == 0 || count > (ulong)maxHeaderBytes || (long)count > file.Length - 8)
            throw new InvalidDataException("Truncated or oversized SafeTensors header.");
        var metadata = GC.AllocateUninitializedArray<byte>((int)count);
        file.ReadExactly(metadata);
        ParseHeader(index, path, metadata, file.Length);
        return metadata.LongLength;
    }

    internal static void ParseHeader(Dictionary<string, WeightSlice> result, string path, byte[] metadata, long length)
    {
        using var document = JsonDocument.Parse(metadata);
        var dataStart = 8L + metadata.Length;
        var spans = new List<(long Start, long End)>();
        var encodings = GgmlRows.Read(document.RootElement);
        foreach (var entry in document.RootElement.EnumerateObject())
        {
            if (entry.NameEquals("__metadata__")) continue;
            var header = entry.Value;
            var offsets = header.GetProperty("data_offsets");
            if (offsets.GetArrayLength() != 2 || entry.Name.Length is 0 or > 1024)
                throw new InvalidDataException("Invalid model tensor name or offset count.");
            var start = offsets[0].GetInt64();
            var end = offsets[1].GetInt64();
            var shape = header.GetProperty("shape");
            if (start < 0 || end < start || end > length - dataStart || shape.GetArrayLength() > 16)
                throw new InvalidDataException("Invalid model tensor range.");
            var dims = shape.EnumerateArray().Select(d => d.GetInt64()).ToArray();
            if (dims.Any(d => d < 0)) throw new InvalidDataException("Invalid tensor dimension.");
            var dtype = header.GetProperty("dtype").GetString() ?? string.Empty;
            var slice = new WeightSlice(entry.Name, path, dataStart + start, end - start, dtype, dims);
            if (encodings != null && encodings.Remove(entry.Name, out var type))
            {
                GgmlRows.Columns(slice, type);
                slice = slice with { Ggml = type };
            }
            if (!result.TryAdd(entry.Name, slice)) throw new InvalidDataException("Duplicate model tensor.");
            spans.Add((start, end));
        }
        if (encodings is { Count: > 0 }) throw GgufHeader.Invalid();
        long next = 0;
        spans.Sort();
        foreach (var span in spans)
        {
            if (span.Start != next) throw new InvalidDataException("Overlapping or missing SafeTensors data.");
            next = span.End;
        }
        if (next != length - dataStart) throw new InvalidDataException("Unexpected trailing SafeTensors data.");
    }
}
