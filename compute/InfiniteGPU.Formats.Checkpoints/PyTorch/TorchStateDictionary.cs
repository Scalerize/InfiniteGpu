using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>
/// A data-only reader for torch.save state dictionaries. Symbols are inert tags. There is no
/// type resolution, object activation, module loading, user-defined code or external resource access.
/// </summary>
internal sealed partial class TorchStateDictionary
{
    internal sealed record Contents(IReadOnlyDictionary<string, View> Tensors, JsonElement? Description);
    internal sealed record Storage(string Key, string DType, int Width, long Count);
    internal sealed record View(Storage Storage, long First, long Count, long[] Dimensions, bool Kernel);
    private sealed record Tag(string Name);
    private sealed class Table() : Dictionary<string, object>(StringComparer.Ordinal);
    private static readonly object None = new();
    private static readonly object Mark = new();
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Dictionary<int, object> _memo = [];
    private readonly List<object> _stack = [];

    private int _position;
    private int _frameEnd;
    private int _operandEnd;

    internal static Contents Read(ReadOnlySpan<byte> bytes, CancellationToken ct = default)
    {
        try
        {
            var reader = new TorchStateDictionary();
            if (!reader.TryRead(bytes, ct, out var value) || reader._position != bytes.Length) throw Invalid();
            return Extract(value, bytes.Length, ct);
        }
        catch (Exception ex) when (ex is OverflowException or ArgumentException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("Malformed tensor dictionary.", ex);
        }
    }

    private object Pop()
    {
        if (_stack.Count == 0) throw Invalid();
        var result = _stack[^1];
        _stack.RemoveAt(_stack.Count - 1);
        return result;
    }

    private object[] PopValues(int count)
    {
        if ((uint)count > _stack.Count) throw Invalid();
        int start = _stack.Count - count;
        var values = new object[count];
        _stack.CopyTo(start, values, 0, count);
        _stack.RemoveRange(start, count);
        return values;
    }

    private object[] Marked()
    {
        int i = _stack.Count - 1;
        while (i >= 0 && !ReferenceEquals(_stack[i], Mark)) i--;
        if (i < 0) throw Invalid();
        var items = PopValues(_stack.Count - i - 1);
        Pop();
        return items;
    }

    private void AppendItems(object[] items)
    {
        if (_stack.Count == 0 || _stack[^1] is not List<object> list) throw Invalid();
        list.AddRange(items);
    }

    private void AppendEntries(object[] items)
    {
        if (_stack.Count == 0 || _stack[^1] is not Table table || (items.Length & 1) != 0) throw Invalid();
        for (int i = 0; i < items.Length; i += 2)
            if (items[i] is not string key || !table.TryAdd(key, items[i + 1])) throw Invalid();
    }

    private void Remember(int key)
    {
        if (key < 0 || _stack.Count == 0 || !_memo.TryAdd(key, _stack[^1])) throw Invalid();
    }

    private object Saved(int key) => _memo.TryGetValue(key, out var item) && !ReferenceEquals(item, Mark)
        ? item : throw Invalid();

    private static Contents Extract(object value, int length, CancellationToken ct)
    {
        if (value is not Table map || map.Count == 0) throw Invalid();
        JsonElement? description = null;
        // A training export may preserve a singleton {"module": state_dict}
        // wrapper. Never guess which of several nested tables contains weights.
        if (map.TryGetValue("module", out var module) && module is Table wrapped)
        {
            if (map.Count != 1 || wrapped.Count == 0) throw Invalid();
            map = wrapped;
        }
        else if (map.TryGetValue("state_dict", out var stateDictionary) && stateDictionary is Table tensors)
        {
            if (tensors.Count == 0 || map.ContainsKey("module")) throw Invalid();
            description = ReadDescription(map, length, ct);
            map = tensors;
        }
        var result = new Dictionary<string, View>(map.Count, StringComparer.Ordinal);
        foreach (var (key, entry) in map)
        {
            if (entry is not View view || string.IsNullOrEmpty(key)) throw Invalid();
            result.Add(key, view);
        }
        return new Contents(result, description);
    }

    // Resume exactly at the start of the first incomplete instruction. Stack and memo
    // are retained, so streamed metadata is decoded once regardless of range boundaries.
    private bool TryRead(ReadOnlySpan<byte> bytes, CancellationToken ct, out object root)
    {
        root = None;
        if (_position == 0)
        {
            if (bytes.Length < 2) return false;
            if (bytes[0] != 0x80 || bytes[1] is < 2 or > 5) throw Invalid();
            _position = 2;
        }
        try { return Parse(bytes, ct, ref root); }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentOutOfRangeException or EndOfStreamException)
        {
            return false;
        }
    }

    private bool Parse(ReadOnlySpan<byte> bytes, CancellationToken ct, ref object root)
    {
        int position = _position, instructions = 0;
        while (position < bytes.Length)
        {
            if ((instructions++ & 4095) == 0) ct.ThrowIfCancellationRequested();
            byte op = bytes[position++];
            switch (op)
            {
                case 0x95: // FRAME
                    long size = Long(bytes, ref position);
                    if (size < 0 || _position < _frameEnd) throw Invalid();
                    _frameEnd = checked(position + (int)size);
                    break;
                case (byte)'(': _stack.Add(Mark); break;
                case (byte)')': _stack.Add(Array.Empty<object>()); break;
                case (byte)'t': _stack.Add(Marked()); break;
                case 0x85 or 0x86 or 0x87: _stack.Add(PopValues(op - 0x84)); break;
                case (byte)'}': _stack.Add(new Table()); break;
                case (byte)'u': AppendEntries(Marked()); break;
                case (byte)']': _stack.Add(new List<object>()); break;
                case (byte)'e': AppendItems(Marked()); break;
                case (byte)'a': AppendItems(PopValues(1)); break;
                case (byte)'G':
                    _stack.Add(BinaryPrimitives.ReadDoubleBigEndian(bytes[position..]));
                    position += sizeof(double);
                    break;
                case (byte)'s': AppendEntries(PopValues(2)); break;
                case (byte)'q': Remember(bytes[position++]); break;
                case (byte)'r': Remember(Int(bytes, ref position)); break;
                case 0x94: Remember(_memo.Count); break;
                case (byte)'h': _stack.Add(Saved(bytes[position++])); break;
                case (byte)'j': _stack.Add(Saved(Int(bytes, ref position))); break;
                case (byte)'N': _stack.Add(None); break;
                case 0x88 or 0x89: _stack.Add(op == 0x88); break;
                case (byte)'K': _stack.Add((long)bytes[position++]); break;
                case (byte)'M':
                    _stack.Add((long)BinaryPrimitives.ReadUInt16LittleEndian(bytes[position..]));
                    position += 2;
                    break;
                case (byte)'J': _stack.Add((long)Int(bytes, ref position)); break;
                case 0x8a:
                    int n = bytes[position++];
                    if (n > 8) throw Invalid();
                    long value = 0;
                    for (int i = 0; i < n; i++) value |= (long)bytes[position++] << (8 * i);
                    if (n > 0 && bytes[position - 1] >= 128) throw Invalid();
                    _stack.Add(value);
                    break;
                case (byte)'X' or 0x8c or 0x8d:
                    int count = op == 0x8c ? bytes[position++] :
                        op == 0x8d ? checked((int)Long(bytes, ref position)) : Int(bytes, ref position);
                    if (count < 0) throw Invalid();
                    _operandEnd = checked(position + count);
                    if (bytes.Length < _operandEnd) return false;
                    _stack.Add(Utf8.GetString(bytes.Slice(position, count)));
                    position += count;
                    break;
                case (byte)'c':
                    _stack.Add(Symbol(Line(bytes, ref position), Line(bytes, ref position)));
                    break;
                case 0x93:
                    if (Pop() is not string member || Pop() is not string module) throw Invalid();
                    _stack.Add(Symbol(module, member));
                    break;
                case (byte)'Q':
                    if (Pop() is not object[] storage) throw Invalid();
                    _stack.Add(ReadStorage(storage));
                    break;
                case (byte)'R':
                    if (Pop() is not object[] args || Pop() is not Tag kind) throw Invalid();
                    _stack.Add(Descriptor(kind, args));
                    break;
                case (byte)'b': // An OrderedDict may carry a separate, non-tensor _metadata table.
                    if (Pop() is not Table state || state.Keys.Any(k => k != "_metadata") ||
                        _stack.Count == 0 || _stack[^1] is not Table) throw Invalid();
                    break;
                case (byte)'.':
                    if (_stack.Count != 1 || _frameEnd > position) throw Invalid();
                    _position = position;
                    root = Pop();
                    return true;
                default: throw Invalid();
            }
            if (_position < _frameEnd && position > _frameEnd) throw Invalid();
            _position = position;
        }
        return false;
    }

    private static Tag Symbol(string module, string member) => (module, member) switch
    {
        ("collections", "OrderedDict") or ("torch._utils", "_rebuild_tensor" or "_rebuild_tensor_v2")
            or ("torch", "FloatStorage" or "DoubleStorage" or "HalfStorage" or "BFloat16Storage" or
                "LongStorage" or "IntStorage" or "ByteStorage" or "CharStorage" or "BoolStorage") => new(member),
        _ => throw Invalid()
    };

    private Storage ReadStorage(object[] fields)
    {
        if (_legacy != null)
        {
            if (fields.Length != 6 || !ReferenceEquals(fields[5], None)) throw Invalid();
            fields = fields[..5];
        }
        if (fields is not ["storage", Tag tag, string key, string, long size] || size < 0 ||
            key.Length == 0 || !key.All(char.IsAsciiDigit)) throw Invalid();
        var (dtype, width) = tag.Name switch
        {
            "FloatStorage" => ("F32", 4), "DoubleStorage" => ("F64", 8),
            "HalfStorage" => ("F16", 2), "BFloat16Storage" => ("BF16", 2),
            "LongStorage" => ("I64", 8), "IntStorage" => ("I32", 4),
            "ByteStorage" or "BoolStorage" => ("U8", 1), "CharStorage" => ("I8", 1),
            _ => throw Invalid()
        };
        var storage = new Storage(key, dtype, width, size);
        _legacy?.Add(storage);
        return storage;
    }

    private static object Descriptor(Tag tag, object[] args)
    {
        if (tag.Name == "OrderedDict" && args.Length == 0) return new Table();
        if (tag.Name is not ("_rebuild_tensor" or "_rebuild_tensor_v2") ||
            args is not [Storage storage, long first, object[] shape, object[] strides, ..] ||
            shape.Length != strides.Length || first < 0 || args.Length is not (4 or 6 or 7)) throw Invalid();
        long elements = 1;
        bool contiguous = true;
        var dimensions = new long[shape.Length];
        for (int i = shape.Length - 1; i >= 0; i--)
        {
            if (shape[i] is not long d || d < 0 || strides[i] is not long stride || stride < 0) throw Invalid();
            if (d > 1 && stride != elements) contiguous = false;
            dimensions[i] = d;
            elements = checked(elements * d);
        }
        if (first > storage.Count - elements) throw Invalid();
        if (!contiguous && (elements == 0 || !DenseKernel(dimensions, strides))) throw Invalid();
        return new View(storage, first, elements, dimensions, !contiguous);
    }

    // A view exported from a transposed matrix or convolution can retain its original
    // [spatial..., input, output] storage. Check every non-singleton axis, fastest first.
    private static bool DenseKernel(long[] dimensions, object[] strides)
    {
        if (dimensions.Length < 2) return false;
        long expected = 1;
        for (int i = 0; i < dimensions.Length; ++i)
        {
            int axis = i < 2 ? i : dimensions.Length + 1 - i;
            if (dimensions[axis] > 1 && (long)strides[axis] != expected) return false;
            expected = checked(expected * dimensions[axis]);
        }
        return true;
    }

    private static string Line(ReadOnlySpan<byte> bytes, ref int position)
    {
        int length = bytes[position..].IndexOf((byte)'\n');
        // Only the fixed module and symbol names in Symbol() can occur in a GLOBAL.
        if (length < 0 && bytes.Length - position <= "_rebuild_tensor_v2".Length) throw new EndOfStreamException();
        if (length <= 0 || length > "_rebuild_tensor_v2".Length) throw Invalid();
        string result = Utf8.GetString(bytes.Slice(position, length));
        position += length + 1;
        return result;
    }

    private static int Int(ReadOnlySpan<byte> bytes, ref int position)
    {
        int value = BinaryPrimitives.ReadInt32LittleEndian(bytes[position..]);
        position += 4;
        return value;
    }

    private static long Long(ReadOnlySpan<byte> bytes, ref int position)
    {
        long value = BinaryPrimitives.ReadInt64LittleEndian(bytes[position..]);
        position += 8;
        return value;
    }

    private static InvalidDataException Invalid() => new("Expected a plain torch.save tensor state dictionary.");
}
