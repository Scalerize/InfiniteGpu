using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Read only graph port and weight names. A multi-GB raw_data field costs a single seek.</summary>
internal sealed class OnnxSignatureReader(Stream source, CancellationToken token)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly HashSet<string> _weights = new(StringComparer.Ordinal);
    private readonly List<string> _inputs = [];
    private readonly List<string> _outputs = [];
    private int _fieldsRemaining = 4_000_000;
    private int _nameBytesRemaining = 8 * 1024 * 1024;

    internal (List<string> Inputs, List<string> Outputs) Read()
    {
        token.ThrowIfCancellationRequested();
        if (!source.CanSeek || !source.CanRead) throw new ArgumentException("Expected a readable seekable model.", nameof(source));
        bool found = false;
        long end = source.Length;
        while (NextMessage(end, out int field, out long next))
        {
            if (field == ModelProto.GraphFieldNumber)
            {
                ReadGraph(next);
                found = true;
            }
            Skip(next);
        }
        if (!found) throw new InvalidDataException("Missing ONNX graph.");
        _inputs.RemoveAll(_weights.Contains);
        return (_inputs, _outputs);
    }

    private void ReadGraph(long end)
    {
        while (NextMessage(end, out int field, out long next))
        {
            switch (field)
            {
                case GraphProto.InputFieldNumber:
                case GraphProto.OutputFieldNumber:
                    var port = Name(next, ValueInfoProto.NameFieldNumber);
                    if (port.Length != 0)
                    {
                        var ports = field == GraphProto.InputFieldNumber ? _inputs : _outputs;
                        if (ports.Count == 4096) throw new InvalidDataException("Too many graph ports to preview.");
                        ports.Add(port);
                    }
                    break;
                case GraphProto.InitializerFieldNumber:
                    _weights.Add(Name(next, TensorProto.NameFieldNumber));
                    break;
                case GraphProto.SparseInitializerFieldNumber:
                    while (NextMessage(next, out int inner, out long nested))
                    {
                        if (inner == SparseTensorProto.ValuesFieldNumber)
                            _weights.Add(Name(nested, TensorProto.NameFieldNumber));
                        Skip(nested);
                    }
                    break;
            }
            Skip(next);
        }
    }

    private string Name(long end, int target)
    {
        string name = "";
        while (NextMessage(end, out int field, out long next))
        {
            if (field == target)
            {
                long count = next - source.Position;
                if (count > 4096 || count > _nameBytesRemaining)
                    throw new InvalidDataException("Graph names exceed the preview limit.");
                _nameBytesRemaining -= (int)count;
                byte[] bytes = new byte[(int)count];
                source.ReadExactly(bytes);
                name = Utf8.GetString(bytes);
            }
            Skip(next);
        }
        return name;
    }

    // The fields of interest are all length-delimited. Unknown fields never escape the enclosing message.
    private bool NextMessage(long end, out int number, out long next)
    {
        while (source.Position < end)
        {
            if (--_fieldsRemaining < 0) throw new InvalidDataException("Too many fields to preview.");
            if ((_fieldsRemaining & 1023) == 0) token.ThrowIfCancellationRequested();
            ulong tag = Varint(end);
            if (tag is < 8 or > uint.MaxValue) throw Invalid();
            switch (tag & 7)
            {
                case 0:
                    Varint(end);
                    break;
                case 1:
                    if (end - source.Position < 8) throw Invalid();
                    Skip(source.Position + 8);
                    break;
                case 2:
                    ulong size = Varint(end);
                    if (size > (ulong)(end - source.Position)) throw Invalid();
                    number = (int)(tag >> 3);
                    next = source.Position + (long)size;
                    return true;
                case 5:
                    if (end - source.Position < 4) throw Invalid();
                    Skip(source.Position + 4);
                    break;
                default:
                    throw Invalid();
            }
        }
        number = 0;
        next = end;
        return false;
    }

    private ulong Varint(long end)
    {
        ulong value = 0;
        for (int shift = 0; shift <= 63; shift += 7)
        {
            if (source.Position >= end) throw Invalid();
            int b = source.ReadByte();
            if (b < 0 || shift == 63 && b > 1) throw Invalid();
            value |= (ulong)(b & 127) << shift;
            if (b < 128) return value;
        }
        throw Invalid();
    }

    private void Skip(long next)
    {
        if (source.Position < next) source.Position = next;
    }

    private static InvalidDataException Invalid() => new("Truncated or malformed ONNX graph metadata.");
}
