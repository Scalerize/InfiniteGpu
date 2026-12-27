using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Read signatures, feature flags and weight names. A multi-GB raw_data field costs a single seek.</summary>
internal sealed partial class OnnxSignatureReader(Stream source, CancellationToken token, bool selfContained = false)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly HashSet<string> _weights = new(StringComparer.Ordinal);
    private readonly List<OnnxPort> _inputs = [];
    private readonly List<OnnxPort> _outputs = [];
    private List<string>? _parameters;
    private long LengthPosition { get; set; }
    private long FieldPosition { get; set; }
    private int _fieldsRemaining = 4_000_000;
    private int _nameBytesRemaining = 8 * 1024 * 1024;

    internal OnnxSignature Read(bool listParameters = false, bool training = false)
    {
        token.ThrowIfCancellationRequested();
        if (listParameters) _parameters = [];
        if (training) _axes = new(StringComparer.Ordinal);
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
            else if (field == ModelProto.OpsetImportFieldNumber) ReadOpset(next, topLevel: true);
            else if (field == ModelProto.FunctionsFieldNumber) ReadRequirements(Part.Function, next);
            else if (field == ModelProto.MetadataPropsFieldNumber) ReadMetadataKey(next);
            Skip(next);
        }
        if (!found) throw new InvalidDataException("Missing ONNX graph.");
        _inputs.RemoveAll(port => _weights.Contains(port.Name));
        if (training) DescribeTrainingInputs();
        else DescribeImages();
        return new OnnxSignature(_inputs, _outputs) { Parameters = _parameters, KernelProfile = _requirements.Profile };
    }

    private void ReadGraph(long end)
    {
        while (NextMessage(end, out int field, out long next))
        {
            switch (field)
            {
                case GraphProto.NodeFieldNumber:
                    ReadRequirements(Part.Node, next);
                    break;
                case GraphProto.InputFieldNumber:
                case GraphProto.OutputFieldNumber:
                    var port = ReadPort(next, field == GraphProto.InputFieldNumber);
                    if (port.Name.Length != 0)
                    {
                        var ports = field == GraphProto.InputFieldNumber ? _inputs : _outputs;
                        if (ports.Count == 4096) throw new InvalidDataException("Too many graph ports to preview.");
                        ports.Add(port);
                    }
                    break;
                case GraphProto.InitializerFieldNumber:
                    _weights.Add(WeightName(next, dense: true));
                    break;
                case GraphProto.SparseInitializerFieldNumber:
                    while (NextMessage(next, out int inner, out long nested))
                    {
                        if (inner == SparseTensorProto.ValuesFieldNumber)
                            _weights.Add(WeightName(nested));
                        Skip(nested);
                    }
                    break;
            }
            Skip(next);
        }
    }

    private string WeightName(long end, bool dense = false)
    {
        string name = "";
        int element = 0;
        while (NextField(end, out int field, out long next, out ulong? value))
        {
            if (field == TensorProto.NameFieldNumber && !value.HasValue) name = ReadName(next);
            if (field == TensorProto.DataTypeFieldNumber)
            {
                element = value is < 32 ? (int)value.Value : 0;
                _requirements.Type(element);
            }
            if (selfContained && field == TensorProto.ExternalDataFieldNumber)
                throw new NotSupportedException("This ONNX graph requires external weights.");
            Skip(next);
        }
        _requirements.Source(name, element);
        if (dense && element == (int)TensorProto.Types.DataType.Float && name.Length > 0 &&
            _parameters is { Count: < 4096 }) _parameters.Add(name);
        return name;
    }

    private string ReadName(long end)
    {
        long count = end - source.Position;
        if (count > 4096 || count > _nameBytesRemaining)
            throw new InvalidDataException("Graph names exceed the preview limit.");
        _nameBytesRemaining -= (int)count;
        byte[] bytes = new byte[(int)count];
        source.ReadExactly(bytes);
        return Utf8.GetString(bytes);
    }

    private OnnxPort ReadPort(long end, bool input)
    {
        string name = "";
        bool dense = false;
        int element = 0;
        long[]? shape = null;
        string?[]? axes = null;
        while (NextMessage(end, out int field, out long next))
        {
            if (field == ValueInfoProto.NameFieldNumber) name = ReadName(next);
            if (field == ValueInfoProto.TypeFieldNumber)
            {
                while (NextMessage(next, out int kind, out long nested))
                {
                    // Both tensor encodings use the same elem_type and shape fields.
                    // Do not recurse into containers or read unknown type payloads.
                    if (kind is TypeProto.TensorTypeFieldNumber or TypeProto.SparseTensorTypeFieldNumber)
                    {
                        dense = kind == TypeProto.TensorTypeFieldNumber;
                        (element, shape, axes) = ReadTensor(nested);
                    }
                    else if (kind is TypeProto.MapTypeFieldNumber or TypeProto.SequenceTypeFieldNumber or
                        TypeProto.OptionalTypeFieldNumber)
                        (element, shape, axes) = (0, null, null);
                    Skip(nested);
                }
            }
            Skip(next);
        }
        if (input && _axes != null) _axes[name] = axes;
        if (input && dense && element == 2 && shape is [>= -1 and <= int.MaxValue])
            (_byteVectors ??= new(StringComparer.Ordinal)).Add(name);
        _requirements.Type(element, port: true);
        if (input) _requirements.Source(name, element);
        else if (dense) _requirements.Dense.Declare(name, element);
        return new OnnxPort(name, OnnxPort.ElementName(element), shape);
    }

    private (int Element, long[]? Shape, string?[]? Axes) ReadTensor(long end)
    {
        int element = 0;
        long[]? shape = null;
        string?[]? axes = null;
        while (NextField(end, out int field, out long next, out ulong? value))
        {
            if (field == TypeProto.Types.Tensor.ElemTypeFieldNumber && value.HasValue)
                element = value.Value <= int.MaxValue ? (int)value.Value : 0;
            if (field == TypeProto.Types.Tensor.ShapeFieldNumber && !value.HasValue)
                shape = ReadShape(next, out axes);
            Skip(next);
        }
        return (element, shape, axes);
    }

    private long[]? ReadShape(long end, out string?[]? axes)
    {
        axes = null;
        var symbols = _axes == null ? null : new string?[OnnxPort.MaxRank];
        Span<long> dimensions = stackalloc long[OnnxPort.MaxRank];
        int rank = 0;
        while (NextMessage(end, out int field, out long next))
        {
            if (field == TensorShapeProto.DimFieldNumber)
            {
                if (rank == dimensions.Length) return null;
                long axis = -1;
                string? symbol = "";
                while (NextField(next, out int inner, out long nested, out ulong? value))
                {
                    if (inner == TensorShapeProto.Types.Dimension.DimValueFieldNumber && value.HasValue)
                    {
                        axis = Math.Max(-1L, unchecked((long)value.Value));
                        symbol = axis < 0 ? "" : null;
                    }
                    if (inner == TensorShapeProto.Types.Dimension.DimParamFieldNumber && !value.HasValue)
                    {
                        axis = -1;
                        if (symbols != null) symbol = ReadName(nested);
                    }
                    Skip(nested);
                }
                if (axis > OnnxPort.MaxSafeDimension) return null;
                if (symbols != null) symbols[rank] = symbol;
                dimensions[rank++] = axis;
            }
            Skip(next);
        }
        axes = symbols?[..rank];
        return dimensions[..rank].ToArray();
    }

    private bool NextMessage(long end, out int number, out long next)
    {
        while (NextField(end, out number, out next, out ulong? value))
            if (!value.HasValue) return true;
        return false;
    }

    // A null value denotes a length-delimited field. Each scalar and nested length
    // is bounded by the current message and consumes the same global field budget.
    private bool NextField(long end, out int number, out long next, out ulong? value)
    {
        value = null;
        while (source.Position < end)
        {
            if (--_fieldsRemaining < 0) throw new InvalidDataException("Too many fields to preview.");
            if ((_fieldsRemaining & 1023) == 0) token.ThrowIfCancellationRequested();
            FieldPosition = source.Position;
            ulong tag = Varint(end);
            if (tag is < 8 or > uint.MaxValue) throw Invalid();
            switch (tag & 7)
            {
                case 0:
                    value = Varint(end);
                    number = (int)(tag >> 3);
                    next = source.Position;
                    return true;
                case 1:
                    if (end - source.Position < 8) throw Invalid();
                    Skip(source.Position + 8);
                    break;
                case 2:
                    LengthPosition = source.Position;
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
