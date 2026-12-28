namespace InfiniteGPU.Compute.Models;

/// <summary>GGUF v2/v3 headers contain typed model and tokenizer fields followed by a tensor directory.
/// No template, script or class supplied in the metadata is evaluated.</summary>
public sealed partial class GgufHeader
{
    private enum Field : uint { U8, I8, U16, I16, U32, I32, F32, Bool, String, Array, U64, I64, F64 }
    private readonly Dictionary<string, object> _fields = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, object> Fields => _fields;
    public string Architecture => Text("general.architecture") ?? throw new InvalidDataException(CheckpointMessages.Missing);
    public int Vocabulary { get; private set; }
    public long TableOffset { get; private set; }
    public long DataOffset { get; private set; }
    public IReadOnlyList<GgufTensor> Tensors { get; private set; } = [];

    public string? Text(string name) => _fields.GetValueOrDefault(name) as string;
    internal T[]? Values<T>(string name) => _fields.TryGetValue(name, out var value)
        ? value as T[] ?? throw Invalid() : null;
    public bool Flag(string name, bool fallback = false) => _fields.TryGetValue(name, out var value)
        ? value is bool flag ? flag : throw Invalid() : fallback;
    public int Number(string name, int? fallback = null) =>
        _fields.TryGetValue(name, out var value) ? value is long n ? checked((int)n) : throw Invalid() :
            fallback ?? throw new NotSupportedException(CheckpointMessages.Incomplete);
    public double Real(string name, double fallback) => !_fields.TryGetValue(name, out var value)
        ? fallback : value switch { double d when double.IsFinite(d) => d, long n => n, _ => throw Invalid() };
    internal static InvalidDataException Invalid() => new("Malformed or incomplete GGUF checkpoint.");

    public static async Task<GgufHeader> ReadAsync(string path, int maxHeaderBytes, bool tokenizer, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, true);
        return await ReadAsync(stream.Length, maxHeaderBytes, tokenizer, async (offset, memory, cancel) =>
        {
            stream.Position = offset;
            await stream.ReadExactlyAsync(memory, cancel).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    internal static async Task<GgufHeader> ReadAsync(long bytes, int maxHeaderBytes, bool tokenizer,
        Func<long, Memory<byte>, CancellationToken, Task> read, CancellationToken ct)
    {
        var header = new GgufHeader();
        if (bytes < 24 || maxHeaderBytes < 24) throw Invalid();
        using var r = new GgufReader(0, Math.Min(bytes, maxHeaderBytes), read, ct) { Guaranteed = 20 };
        if (await r.IntegerAsync(4) != 0x46554747) throw Invalid();
        r.Guaranteed = 16;
        if (await r.IntegerAsync(4) is not (2 or 3)) throw new NotSupportedException("Expected a GGUF v2 or v3 file.");
        r.Guaranteed = 8;
        int tensors = await r.CountAsync(8, MinimumTensor);
        r.Guaranteed = (long)tensors * MinimumTensor;
        int metadata = await r.CountAsync(8, 14);
        if (metadata == 0) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < metadata; i++)
        {
            ct.ThrowIfCancellationRequested();
            long floor = (long)tensors * MinimumTensor + (metadata - i - 1L) * 14;
            r.Guaranteed = floor + 5; // a type tag and at least one byte of value
            string key = await r.TextAsync();
            if (key.Length == 0 || !seen.Add(key)) throw Invalid();
            r.Guaranteed = floor + 1;
            var kind = (Field)await r.IntegerAsync(4);
            r.Guaranteed = floor;
            var value = kind == Field.Array ? await header.ArrayAsync(r, key, tokenizer, ct) :
                await ScalarAsync(r, kind, !key.StartsWith("tokenizer.chat_template", StringComparison.Ordinal));
            if (value != null) header._fields.Add(key, value);
        }
        int alignment = header.Number("general.alignment", 32);
        if (alignment <= 0 || (alignment & (alignment - 1)) != 0) throw Invalid();
        header.TableOffset = r.Position;
        if (tensors == 0)
        {
            // gguf-split can put the tokenizer and model metadata in a standalone first file.
            if (header.Number("split.no", -1) != 0 || header.Number("split.count", 0) < 2) throw Invalid();
            header.DataOffset = checked((r.Position + alignment - 1) & -(long)alignment);
            if (header.DataOffset > bytes) throw Invalid();
        }
        else (header.Tensors, header.DataOffset) = await DirectoryAsync(r, tensors, alignment, bytes, ct);
        if (header.DataOffset > maxHeaderBytes) throw Invalid();
        return header;
    }

    private static int ElementBytes(Field field) => field switch
    {
        Field.U8 or Field.I8 or Field.Bool => 1,
        Field.U16 or Field.I16 => 2,
        Field.U32 or Field.I32 or Field.F32 => 4,
        Field.U64 or Field.I64 or Field.F64 or Field.String => 8,
        _ => throw new NotSupportedException("Unsupported GGUF metadata type.")
    };

    private static async ValueTask<object?> ScalarAsync(GgufReader reader, Field field, bool retain)
    {
        if (field == Field.String)
        {
            string value = await reader.TextAsync(retain);
            return retain ? value : null;
        }
        ulong raw = await reader.IntegerAsync(ElementBytes(field));
        return field switch
        {
            Field.Bool when raw <= 1 => raw != 0,
            Field.U8 or Field.U16 or Field.U32 => (long)raw,
            Field.U64 when raw <= long.MaxValue => (long)raw,
            Field.U64 => raw,
            Field.I8 => (long)unchecked((sbyte)raw),
            Field.I16 => (long)unchecked((short)raw),
            Field.I32 => (long)unchecked((int)raw),
            Field.I64 => unchecked((long)raw),
            Field.F32 => (double)BitConverter.UInt32BitsToSingle((uint)raw),
            Field.F64 => BitConverter.UInt64BitsToDouble(raw),
            _ => throw Invalid()
        };
    }

    private async ValueTask<object?> ArrayAsync(GgufReader reader, string key, bool tokenizer, CancellationToken ct)
    {
        var field = (Field)await reader.IntegerAsync(4);
        int width = ElementBytes(field);
        int count = await reader.CountAsync(8, width);
        bool originalShape = key.StartsWith(GgmlRows.ShapeKey, StringComparison.Ordinal);
        if (originalShape && (field is not (Field.I32 or Field.U32) || count is < 1 or > 5)) throw Invalid();
        if (key.EndsWith(".attention.sliding_window_pattern", StringComparison.Ordinal))
        {
            if (field is not (Field.Bool or Field.U8 or Field.I8 or Field.U32 or Field.I32)) throw Invalid();
            var sliding = new bool[count];
            long floor = reader.Guaranteed;
            for (int i = 0; i < count; ++i)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                reader.Guaranteed = floor + (count - i - 1L) * width;
                sliding[i] = await reader.IntegerAsync(width) switch { 0 => false, 1 => true, _ => throw Invalid() };
            }
            return sliding;
        }
        bool tokens = key == "tokenizer.ggml.tokens";
        if (tokenizer && key == "tokenizer.ggml.precompiled_charsmap")
        {
            if (field != Field.U8) throw Invalid();
            var table = new byte[count];
            long floor = reader.Guaranteed;
            for (int i = 0; i < count; ++i)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                reader.Guaranteed = floor + count - i - 1;
                table[i] = (byte)await reader.IntegerAsync(1);
            }
            return table;
        }
        if (tokenizer && (key == "tokenizer.ggml.scores" && field != Field.F32 ||
            key == "tokenizer.ggml.token_type" && field is not (Field.I32 or Field.U32)))
            throw Invalid();
        if (tokens)
        {
            if (field != Field.String) throw Invalid();
            Vocabulary = count;
        }
        if (field == Field.String)
        {
            var values = tokenizer && (tokens || key == "tokenizer.ggml.merges") ? new string[count] : null;
            long floor = reader.Guaranteed;
            for (int i = 0; i < count; ++i)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                reader.Guaranteed = floor + (count - i - 1L) * 8;
                var text = await reader.TextAsync(values != null);
                if (values != null) values[i] = text;
            }
            return values;
        }
        if (field is Field.I32 or Field.U32 && (originalShape || key.EndsWith(".dimension_sections", StringComparison.Ordinal) ||
            key.EndsWith(".head_count_kv", StringComparison.Ordinal) || tokenizer && key == "tokenizer.ggml.token_type"))
        {
            var values = new int[count];
            long floor = reader.Guaranteed;
            for (int i = 0; i < count; i++)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                reader.Guaranteed = floor + (count - i - 1L) * width;
                values[i] = unchecked((int)await reader.IntegerAsync(width));
            }
            return values;
        }
        if (field == Field.F32 && tokenizer && key == "tokenizer.ggml.scores")
        {
            var values = new float[count];
            long floor = reader.Guaranteed;
            for (int i = 0; i < count; i++)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                reader.Guaranteed = floor + (count - i - 1L) * width;
                values[i] = BitConverter.UInt32BitsToSingle((uint)await reader.IntegerAsync(width));
            }
            return values;
        }
        reader.Skip((long)count * width);
        return null;
    }
}
