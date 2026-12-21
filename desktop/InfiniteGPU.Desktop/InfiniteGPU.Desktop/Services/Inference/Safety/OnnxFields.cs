using System;
using System.IO;

namespace InfiniteGPU.Desktop.Services.Inference;

/// <summary>Length-checked protobuf cursor. No recursion, groups or decoding of bulk tensor data.</summary>
internal ref struct OnnxFields(ReadOnlyMemory<byte> source)
{
    private int _offset;
    private readonly ReadOnlyMemory<byte> _source = source;
    public uint Tag { get; private set; }
    public int Number => (int)(Tag >> 3);
    public ReadOnlyMemory<byte> Payload { get; private set; }
    public ReadOnlySpan<byte> Encoded => _source.Span[_start.._offset];
    private int _start;

    public bool Next()
    {
        if (_offset == _source.Length) return false;
        _start = _offset;
        Tag = checked((uint)ReadVarint());
        if (Number == 0) throw Malformed();
        int length;
        switch (Tag & 7)
        {
            case 0:
                int value = _offset;
                ReadVarint();
                Payload = _source[value.._offset];
                return true;
            case 1: length = 8; break;
            case 2: length = checked((int)ReadVarint()); break;
            case 5: length = 4; break;
            default: throw Malformed();
        }
        if (length > _source.Length - _offset) throw Malformed();
        Payload = _source.Slice(_offset, length);
        _offset += length;
        return true;
    }

    private ulong ReadVarint()
    {
        ulong value = 0;
        var data = _source.Span;
        for (int shift = 0; shift < 64; shift += 7)
        {
            if (_offset == data.Length) throw Malformed();
            byte b = data[_offset++];
            if (shift == 63 && b > 1) throw Malformed();
            value |= (ulong)(b & 127) << shift;
            if (b < 128) return value;
        }
        throw Malformed();
    }

    internal static InvalidDataException Malformed() => new("Malformed or ambiguous ONNX protobuf.");
}
