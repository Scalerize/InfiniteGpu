using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

/// <summary>Lower bound, functional ATen calls after type promotion and overload resolution.</summary>
public static class TorchOperations
{
    public static Convolution Convolution(int spatialRank, long groups, bool bias,
        ReadOnlySpan<long> stride, ReadOnlySpan<long> padding, ReadOnlySpan<long> dilation)
    {
        if (padding.Length != spatialRank || stride.Length != spatialRank || dilation.Length != spatialRank)
            throw new InvalidDataException("Expected one entry per spatial axis.");
        return new(spatialRank, groups, bias, stride, padding, dilation);
    }

    public static PortableOperation Tensor(string name, int arity, double alpha = 1)
    {
        if (OperationNames.Torch(name) is not { } kind || alpha != 1 ||
            kind > OperationKind.MatMul || name is "mm" or "bmm")
            throw new NotSupportedException("Unsupported tensor overload or scaling.");
        var operation = new TensorOperation(kind);
        return operation.Accepts(arity) ? operation : throw new InvalidDataException("ATen tensor count mismatch.");
    }

    public static Reduction Reduce(string name, ReadOnlySpan<long> axes, bool keepDimensions) =>
        new(OperationNames.Torch(name) ?? throw new NotSupportedException("Unknown reduction."), axes, keepDimensions);

    public static AxisOperation OnAxis(string name, long axis) =>
        new(OperationNames.Torch(name) ?? throw new NotSupportedException("Unknown axis operation."), axis);
}
