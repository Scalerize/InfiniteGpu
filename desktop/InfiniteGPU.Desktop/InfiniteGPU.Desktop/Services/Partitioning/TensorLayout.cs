using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;
using Dimension = Onnx.TensorShapeProto.Types.Dimension;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Concrete shape for admission. Symbolic declarations are kept separately for exported ONNX graphs.</summary>
internal readonly record struct TensorLayout(int ElementType, long[] Dimensions, long[]? Integers = null, double[]? Reals = null)
{
    internal const int MaxRank = 256;

    public long ByteCount => Bytes(ElementType, Elements(Dimensions));

    public static long Elements(IReadOnlyList<long> shape)
    {
        if (shape.Count > MaxRank)
            throw new NotSupportedException("Tensor rank exceeds the compiler limit.");
        bool empty = false;
        long count = 1; // A rank-zero tensor is a scalar.
        for (int i = 0; i < shape.Count; i++)
        {
            if (shape[i] is < 0 or > int.MaxValue) throw new InvalidOperationException("An ONNX dimension is out of bounds.");
            if (shape[i] == 0) empty = true;
            else count = checked(count * shape[i]); // Stride arithmetic still matters for an empty tensor.
        }
        return empty ? 0 : count;
    }

    public static long Bytes(int type, long elements) => type switch
    {
        1 or 6 or 12 => checked(elements * 4),
        2 or 3 or 9 or 17 or 18 or 19 or 20 or 24 => elements,
        4 or 5 or 10 or 16 => checked(elements * 2),
        7 or 11 or 13 or 14 => checked(elements * 8),
        15 => checked(elements * 16),
        21 or 22 or 23 => elements / 2 + elements % 2, // Packed four-bit weights.
        8 => throw new NotSupportedException("Variable-length strings require an explicit byte bound."),
        _ => throw new NotSupportedException($"Unsupported ONNX element type {type}.")
    };

    // Compatible with the binary transport. Unsupported intermediate types stay local.
    public bool CanTransfer => ElementType is >= 1 and <= 7 or >= 9 and <= 13 or 16;

    public static Dictionary<string, TensorLayout> ReadInputs(IReadOnlyList<NamedOnnxValue> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var result = new Dictionary<string, TensorLayout>(inputs.Count, StringComparer.Ordinal);
        foreach (var item in inputs)
        {
            var value = item.Value switch
            {
                Tensor<float> t => Read(1, t),
                Tensor<byte> t => Read(2, t),
                Tensor<sbyte> t => Read(3, t),
                Tensor<ushort> t => Read(4, t),
                Tensor<short> t => Read(5, t),
                Tensor<int> t => Read(6, t),
                Tensor<long> t => Read(7, t),
                Tensor<bool> t => Read(9, t),
                Tensor<Float16> t => Read(10, t),
                Tensor<double> t => Read(11, t),
                Tensor<uint> t => Read(12, t),
                Tensor<ulong> t => Read(13, t),
                Tensor<BFloat16> t => Read(16, t),
                _ => throw new NotSupportedException("Only fixed-width ONNX numeric and boolean input tensors can be partitioned.")
            };
            if (string.IsNullOrWhiteSpace(item.Name) || !result.TryAdd(item.Name, value))
                throw new ArgumentException("Input names must be nonempty and unique.", nameof(inputs));
        }
        return result;

        static TensorLayout Read<T>(int type, Tensor<T> tensor)
        {
            var shape = tensor.Dimensions;
            var dimensions = new long[shape.Length];
            for (int i = 0; i < shape.Length; i++) dimensions[i] = shape[i];
            long[]? integers = null;
            if (shape.Length <= 1 && type is 6 or 7 && tensor.Length <= MaxRank)
            {
                integers = new long[(int)tensor.Length];
                for (int i = 0; i < integers.Length; i++)
                    integers[i] = tensor is Tensor<int> ints ? ints.GetValue(i) : ((Tensor<long>)(object)tensor).GetValue(i);
            }
            double[]? reals = null;
            if (shape.Length <= 1 && type is 1 or 11 && tensor.Length <= MaxRank)
            {
                reals = new double[(int)tensor.Length];
                for (int i = 0; i < reals.Length; i++)
                    reals[i] = tensor is Tensor<float> values ? values.GetValue(i) : ((Tensor<double>)(object)tensor).GetValue(i);
            }
            return new(type, dimensions, integers, reals);
        }
    }

    public static void Bind(ValueInfoProto value, TensorLayout actual, Dictionary<string, long> symbols)
    {
        var tensor = value.Type?.TensorType;
        if (tensor is null || tensor.ElemType <= 0 ||
            (actual.ElementType != 0 && tensor.ElemType != actual.ElementType))
            throw new ArgumentException("An input tensor type does not match the model.");
        if (tensor.Shape == null) return;
        var dims = tensor.Shape.Dim;
        if (actual.Dimensions.Length != dims.Count) throw new ArgumentException("Input rank does not match the model.");
        for (int i = 0; i < dims.Count; i++)
        {
            var dim = dims[i];
            long size = actual.Dimensions[i];
            if (size < 0 || (dim.ValueCase == Dimension.ValueOneofCase.DimValue && size != dim.DimValue))
                throw new ArgumentException($"Input dimension {i} does not match the model.");
            if (!string.IsNullOrEmpty(dim.DimParam) && !symbols.TryAdd(dim.DimParam, size)
                && symbols[dim.DimParam] != size)
                throw new ArgumentException("The same symbolic dimension was bound to inconsistent lengths.");
        }
    }

    public static TensorLayout? Resolve(ValueInfoProto? declaration, IReadOnlyDictionary<string, long> symbols)
    {
        var tensor = declaration?.Type?.TensorType;
        if (tensor?.Shape is null || tensor.ElemType == 0) return null;
        var dims = tensor.Shape.Dim;
        if (dims.Count > MaxRank) throw new NotSupportedException("Unsupported tensor rank.");
        var sizes = new long[dims.Count];
        for (int i = 0; i < sizes.Length; i++)
        {
            if (dims[i].ValueCase == Dimension.ValueOneofCase.DimValue) sizes[i] = dims[i].DimValue;
            else if (!symbols.TryGetValue(dims[i].DimParam, out sizes[i])) return null;
        }
        return new(tensor.ElemType, sizes);
    }

    public ValueInfoProto AsBoundary(string name)
    {
        // Do not bake a particular run's batch size or sequence length into an unannotated boundary.
        var shape = new TensorShapeProto();
        for (int i = 0; i < Dimensions.Length; i++) shape.Dim.Add(new Dimension());
        return new ValueInfoProto
        {
            Name = name,
            Type = new TypeProto { TensorType = new TypeProto.Types.Tensor { ElemType = ElementType, Shape = shape } }
        };
    }
}
