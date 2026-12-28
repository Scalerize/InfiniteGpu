using System;
using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Contracts.Models;
using global::Onnx;
using Dimension = global::Onnx.TensorShapeProto.Types.Dimension;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Concrete dimensions or inclusive upper limits for admission. Output declarations stay symbolic.</summary>
internal readonly record struct TensorLayout(int ElementType, long[] Dimensions, long[]? Integers = null, double[]? Reals = null)
{
    internal const int MaxRank = 256;
    internal const int MaxMetadataVectorBytes = MaxRank * sizeof(long);

    internal IterationIndex? Counter { get; init; }
    internal bool UniformByteVector { get; init; }
    internal RegionBounds? Regions { get; init; }
    internal RasterExtent? EncodedImage { get; init; }
    internal long[]? Minimum { get; private init; }
    internal long[] LowerDimensions => Minimum ?? Dimensions;
    internal bool HasVariableSize => Minimum != null;
    internal bool IsVariable(int axis) => Minimum != null && Minimum[axis] != Dimensions[axis];

    internal TensorLayout WithMinimum(long[] lower)
    {
        if (lower.AsSpan().SequenceEqual(Dimensions)) return this with { Minimum = null };
        if (lower.Length != Dimensions.Length || lower.Length > MaxRank)
            throw new InvalidOperationException("The graph cannot change the rank of a bounded tensor.");
        for (int i = 0; i < lower.Length; i++)
            if (lower[i] < 0 || lower[i] > Dimensions[i])
                throw new InvalidOperationException("Invalid interval for an ONNX axis.");
        return this with { Minimum = lower, Integers = null, Reals = null, Counter = null, UniformByteVector = false, Regions = null };
    }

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
        25 or 26 => elements / 4 + (elements % 4 == 0 ? 0 : 1), // Four low-to-high two-bit lanes per byte.
        8 => throw new NotSupportedException("Variable-length strings require an explicit byte bound."),
        _ => throw new NotSupportedException($"Unsupported ONNX element type {type}.")
    };

    // Compatible with the binary transport. Unsupported intermediate types stay local.
    public bool CanTransfer => KernelProfileDto.CanTransfer(ElementType);

    // A terminal selection may promise a particular cardinality. The promise must
    // be checked against the actual result, never used to reduce its memory budget.
    public static bool Bind(ValueInfoProto value, TensorLayout actual, Dictionary<string, long> symbols,
        bool allowResultCheck = false)
    {
        var tensor = value.Type?.TensorType;
        if (tensor is null || tensor.ElemType <= 0 ||
            (actual.ElementType != 0 && tensor.ElemType != actual.ElementType))
            throw new ArgumentException("An input tensor type does not match the model.");
        if (tensor.Shape == null) return false;
        bool checkResult = false;
        var dims = tensor.Shape.Dim;
        if (actual.Dimensions.Length != dims.Count) throw new ArgumentException("Input rank does not match the model.");
        for (int i = 0; i < dims.Count; i++)
        {
            var dim = dims[i];
            long size = actual.Dimensions[i];
            if (actual.IsVariable(i))
            {
                if (dim.ValueCase == Dimension.ValueOneofCase.DimValue)
                {
                    if (!allowResultCheck || dim.DimValue < actual.LowerDimensions[i] || dim.DimValue > size)
                        throw new ArgumentException("A data-dependent axis needs a dynamic ONNX declaration.");
                    checkResult = true;
                }
                // Never bind a symbolic length to the upper bound. An empty axis is a valid result.
                if (!string.IsNullOrEmpty(dim.DimParam) && !symbols.TryAdd(dim.DimParam, -1) &&
                    symbols[dim.DimParam] >= 0)
                    throw new ArgumentException("A variable output reuses a fixed input dimension.");
                continue;
            }
            if (size < 0 || (dim.ValueCase == Dimension.ValueOneofCase.DimValue && size != dim.DimValue))
                throw new ArgumentException($"Input dimension {i} does not match the model.");
            if (!string.IsNullOrEmpty(dim.DimParam) && !symbols.TryAdd(dim.DimParam, size)
                && symbols[dim.DimParam] != size)
                throw new ArgumentException("The same symbolic dimension was bound to inconsistent lengths.");
        }
        return checkResult;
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
            else if (!symbols.TryGetValue(dims[i].DimParam, out sizes[i]) || sizes[i] < 0) return null;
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
