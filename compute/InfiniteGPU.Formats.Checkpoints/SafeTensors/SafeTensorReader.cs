using System.Buffers.Binary;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace InfiniteGPU.Compute.Models;

/// <summary>Only index metadata and byte ranges are read. No repository code is loaded.</summary>
public static partial class SafeTensorReader
{
    public const int MaxHeaderBytes = 32 * 1024 * 1024;
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 16 };

    [GeneratedRegex(@"\A[a-zA-Z0-9_-][a-zA-Z0-9._-]{0,180}\.safetensors\z", RegexOptions.CultureInvariant)]
    private static partial Regex LocalShard();
    public static bool IsShardName(string name) => LocalShard().IsMatch(name);

    internal static void ReadDirectory(Dictionary<string, WeightSlice> result, string directory,
        int maxHeaderBytes, int maxFiles)
    {
        if (maxFiles < 1 || maxHeaderBytes < 2) throw Invalid();
        string path = Path.Combine(directory, "model.safetensors.index.json");
        if (!File.Exists(path))
        {
            ReadShard(result, Path.Combine(directory, "model.safetensors"), maxHeaderBytes);
            return;
        }

        using var stream = Open(path);
        if (stream.Length > Math.Min(maxHeaderBytes, MaxHeaderBytes)) throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(stream, Strict);
            var map = document.RootElement.GetProperty("weight_map");
            var files = new HashSet<string>(StringComparer.Ordinal);
            int names = 0;
            foreach (var item in map.EnumerateObject())
            {
                var file = item.Value.GetString() ?? string.Empty;
                if (!IsShardName(file)) throw Invalid();
                if (files.Add(file))
                {
                    if (files.Count > maxFiles) throw Invalid();
                    ReadShard(result, Path.Combine(directory, file), maxHeaderBytes);
                }
                if (!result.TryGetValue(item.Name, out var value) ||
                    !string.Equals(Path.GetFileName(value.File), file, StringComparison.Ordinal))
                    throw new InvalidDataException("SafeTensors index does not match the shard.");
                names++;
            }
            if (names == 0 || names != result.Count) throw Invalid();
        }
        catch (Exception ex) when (IsMalformed(ex))
        {
            throw Invalid();
        }
    }

    private static FileStream Open(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("Expected a regular checkpoint file.");
        return File.OpenRead(path);
    }

    internal static long ReadShard(Dictionary<string, WeightSlice> index, string path, int maxHeaderBytes)
    {
        if (maxHeaderBytes < 2) throw Invalid();
        using var file = Open(path);
        if (file.Length < 10) throw Invalid();
        Span<byte> size = stackalloc byte[8];
        file.ReadExactly(size);
        var count = BinaryPrimitives.ReadUInt64LittleEndian(size);
        if (count < 2 || count > (ulong)Math.Min(maxHeaderBytes, MaxHeaderBytes) || (long)count > file.Length - 8)
            throw new InvalidDataException("Truncated or oversized SafeTensors header.");
        var metadata = GC.AllocateUninitializedArray<byte>((int)count);
        file.ReadExactly(metadata);
        ParseHeader(index, path, metadata, file.Length);
        return metadata.LongLength;
    }

    /// <summary>Validate the index of a single in-memory file. Offsets refer to its original bytes.</summary>
    public static IReadOnlyDictionary<string, WeightSlice> IndexBuffer(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 10) throw new InvalidDataException("Truncated checkpoint.");
        long count = BinaryPrimitives.ReadInt64LittleEndian(bytes);
        if (count is < 2 or > MaxHeaderBytes || count > bytes.Length - 8)
            throw new InvalidDataException("Invalid checkpoint header size.");
        var index = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
        ParseHeader(index, string.Empty, bytes.Slice(8, (int)count).ToArray(), bytes.Length);
        return index;
    }

    internal static void ParseHeader(Dictionary<string, WeightSlice> result, string path, byte[] metadata, long length)
    {
        if (metadata.Length is < 2 or > MaxHeaderBytes || length < 8L + metadata.Length) throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(metadata, Strict);
            ReadHeader(result, path, document, metadata.Length, length);
        }
        catch (Exception ex) when (IsMalformed(ex))
        {
            throw Invalid();
        }
    }

    private static void ReadHeader(Dictionary<string, WeightSlice> result, string path, JsonDocument document,
        int headerBytes, long length)
    {
        var dataStart = 8L + headerBytes;
        var spans = new List<(long Start, long End)>();
        var encodings = GgmlRows.Read(document.RootElement);
        foreach (var entry in document.RootElement.EnumerateObject())
        {
            if (entry.NameEquals("__metadata__"))
            {
                foreach (var field in entry.Value.EnumerateObject())
                    if (field.Value.ValueKind != JsonValueKind.String) throw Invalid();
                continue;
            }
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
            slice.ValidateExtent(length);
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

    private static bool IsMalformed(Exception ex) =>
        ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException or OverflowException;

    private static InvalidDataException Invalid() => new("Invalid SafeTensors metadata or tensor extent.");
}
