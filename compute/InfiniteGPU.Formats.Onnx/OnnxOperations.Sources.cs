using System.Buffers.Binary;
using InfiniteGPU.Compute.Operators;
using Onnx;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    // Only the graph reader knows whether a named initializer can also be fed or updated.
    // Bind values only when the caller supplied all immutable operands in source order.
    private static PortableOperation? ReadSource(NodeProto node, OperationKind kind, int revision,
        IReadOnlyList<TensorProto?>? parameters)
    {
        if (node.Output is not [{ Length: > 0 }]) return null;
        try
        {
            if (kind == OperationKind.Constant)
            {
                if (parameters != null || node.Input.Count != 0 ||
                    node.Attribute is not [{ RefAttrName.Length: 0 } attribute]) return null;
                return (attribute.Name, attribute.Type) switch
                {
                    ("value", AttributeKind.Tensor) when attribute.T != null => ReadLiteral(attribute.T),
                    ("value_float", AttributeKind.Float) when revision >= 12 => TensorLiteral.Floats([], [attribute.F]),
                    ("value_int", AttributeKind.Int) when revision >= 12 => TensorLiteral.Integers([], [attribute.I]),
                    ("value_floats", AttributeKind.Floats) when revision >= 12 &&
                        attribute.Floats.Count is > 0 and <= TensorLiteral.MaximumElements =>
                        TensorLiteral.Floats([attribute.Floats.Count], [.. attribute.Floats]),
                    ("value_ints", AttributeKind.Ints) when revision >= 12 &&
                        attribute.Ints.Count is > 0 and <= TensorLiteral.MaximumElements =>
                        TensorLiteral.Integers([attribute.Ints.Count], [.. attribute.Ints]),
                    _ => null
                };
            }

            if (kind == OperationKind.NonMaxSuppression) return ReadDetection(node, parameters);
            if (kind == OperationKind.MelWeightMatrix)
            {
                if (node.Input.Count != 5 || node.Input.Contains(node.Output[0]) ||
                    !Accepts(node, "output_datatype") || Integer(node, "output_datatype", 1) != 1 ||
                    parameters is not { Count: 5 }) return null;
                Span<int> geometry = stackalloc int[3];
                Span<float> limits = stackalloc float[2];
                for (int i = 0; i < parameters.Count; ++i)
                {
                    if (parameters[i] is not { Name.Length: > 0, Dims.Count: 0 } p || p.Name != node.Input[i]) return null;
                    if (i < 3)
                    {
                        if (p.DataType != parameters[0]!.DataType ||
                            IndexVector(p, 1, scalar: true) is not [long n] || n is < 1 or > int.MaxValue) return null;
                        geometry[i] = (int)n;
                    }
                    else if (p.DataType == (int)ScalarType.Float32 && ReadLiteral(p) is { } edge)
                        limits[i - 3] = BinaryPrimitives.ReadSingleLittleEndian(edge.Data.AsSpan());
                    else return null;
                }
                return new MelFilterBank(geometry[0], geometry[1], geometry[2], limits[0], limits[1]);
            }

            if (kind != OperationKind.Range || node.Input.Count != 3 || node.Attribute.Count != 0 ||
                parameters is not { Count: 3 }) return null;
            var numbers = new TensorLiteral[3];
            for (int i = 0; i < numbers.Length; ++i)
            {
                if (parameters[i] is not { Name.Length: > 0, Dims.Count: 0 } parameter ||
                    parameter.Name != node.Input[i] || ReadLiteral(parameter) is not { } number ||
                    i > 0 && number.Type != numbers[0].Type) return null;
                numbers[i] = number;
            }
            return numbers[0].Type switch
            {
                ScalarType.Int64 => new ArithmeticRange(Long(0), Long(1), Long(2)),
                ScalarType.Float32 => new ArithmeticRange(Real(0), Real(1), Real(2)),
                _ => null
            };

            long Long(int i) => BinaryPrimitives.ReadInt64LittleEndian(numbers[i].Data.AsSpan());
            float Real(int i) => BinaryPrimitives.ReadSingleLittleEndian(numbers[i].Data.AsSpan());
        }
        catch (ArgumentException) { return null; }
    }

    private static TensorLiteral? ReadLiteral(TensorProto tensor)
    {
        if (tensor.DataLocation != TensorProto.Types.DataLocation.Default || tensor.Segment != null ||
            tensor.ExternalData.Count != 0 || tensor.Dims.Count > 32 || tensor.DoubleData.Count != 0 ||
            tensor.Uint64Data.Count != 0 || tensor.StringData.Count != 0) return null;
        long[] shape = [.. tensor.Dims];
        var type = (ScalarType)tensor.DataType;
        if (tensor.RawData.Length != 0)
            return tensor.FloatData.Count == 0 && tensor.Int64Data.Count == 0 &&
                tensor.Int32Data.Count == 0 && tensor.RawData.Length <= TensorLiteral.MaximumElements * sizeof(long)
                ? new TensorLiteral(type, shape, tensor.RawData.Span) : null;

        return type switch
        {
            ScalarType.Float32 when tensor.FloatData.Count is > 0 and <= TensorLiteral.MaximumElements &&
                tensor.Int64Data.Count == 0 && tensor.Int32Data.Count == 0 =>
                TensorLiteral.Floats(shape, [.. tensor.FloatData]),
            ScalarType.Int64 when tensor.Int64Data.Count is > 0 and <= TensorLiteral.MaximumElements &&
                tensor.FloatData.Count == 0 && tensor.Int32Data.Count == 0 =>
                TensorLiteral.Integers(shape, [.. tensor.Int64Data]),
            ScalarType.Bool when tensor.Int32Data.Count is > 0 and <= TensorLiteral.MaximumElements &&
                tensor.Int64Data.Count == 0 && tensor.FloatData.Count == 0 && tensor.Int32Data.All(n => n is 0 or 1) =>
                new TensorLiteral(type, shape, [.. tensor.Int32Data.Select(n => (byte)n)]),
            _ => null
        };
    }
}
