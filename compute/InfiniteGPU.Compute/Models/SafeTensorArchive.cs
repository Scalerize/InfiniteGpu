using System.Buffers.Binary;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace InfiniteGPU.Compute.Models;

public sealed record WeightSlice(string Name, string File, long Offset, long Length, string DType, long[] Dimensions)
{
    public void Validate(TensorShape shape)
    {
        if (shape.Name != Name || !shape.Dimensions.AsSpan().SequenceEqual(Dimensions) ||
            DType is not ("F32" or "F16" or "BF16") ||
            checked(shape.Elements * (DType == "F32" ? 4 : 2)) != Length)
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

    public SafeTensorArchive(string directory)
    {
        directory = Path.GetFullPath(directory);
        var index = Path.Combine(directory, "model.safetensors.index.json");
        if (!File.Exists(index))
        {
            LoadShard(Path.Combine(directory, "model.safetensors"));
            return;
        }

        using var stream = File.OpenRead(index);
        if (stream.Length > MaxHeaderBytes) throw new InvalidDataException("Oversized SafeTensors index.");
        using var document = JsonDocument.Parse(stream);
        var map = document.RootElement.GetProperty("weight_map");
        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in map.EnumerateObject())
        {
            var file = item.Value.GetString() ?? string.Empty;
            if (!LocalShard().IsMatch(file) || files.Count > 8192) throw new InvalidDataException("Invalid SafeTensors shard name.");
            if (files.Add(file)) LoadShard(Path.Combine(directory, file));
            if (!string.Equals(Path.GetFileName(Resolve(item.Name).File), file, StringComparison.Ordinal))
                throw new InvalidDataException("SafeTensors index does not match the shard.");
        }
    }

    public WeightSlice Resolve(string name) => _index.TryGetValue(name, out var value)
        ? value : throw new InvalidDataException($"Missing model tensor {name}.");

    private void LoadShard(string path)
    {
        using var file = File.OpenRead(path);
        Span<byte> size = stackalloc byte[8];
        file.ReadExactly(size);
        var count = BinaryPrimitives.ReadUInt64LittleEndian(size);
        if (count is 0 or > MaxHeaderBytes || (long)count > file.Length - 8)
            throw new InvalidDataException("Truncated or oversized SafeTensors header.");
        var metadata = GC.AllocateUninitializedArray<byte>((int)count);
        file.ReadExactly(metadata);
        ParseHeader(_index, path, metadata, file.Length);
    }

    internal static void ParseHeader(Dictionary<string, WeightSlice> result, string path, byte[] metadata, long length)
    {
        using var document = JsonDocument.Parse(metadata);
        var dataStart = 8L + metadata.Length;
        var spans = new List<(long Start, long End)>();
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
            if (!result.TryAdd(entry.Name, slice)) throw new InvalidDataException("Duplicate model tensor.");
            spans.Add((start, end));
        }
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
