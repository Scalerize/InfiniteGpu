using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public enum ModelQuery
{
    Is, IsNot, Assert, Unwrap, Hash, Range, SizeRange,
    ParseDevice, IndexedDevice, DeviceEqual, DeviceNotEqual,
    CanCast, Promote, TensorScalar, ScalarPair, ScalarTensor, TensorPair,
    CpuCapability, NnPackAvailable, CudnnFlattenWeight, VulkanAvailable, CpuAutocast, DeviceAutocast,
    AutocastType, GradEnabled, Tracing, Scripting, HasTorchFunction,
    AttentionBackend, CtcListLengths, CtcTensorLengths,
    EnumEqual, EnumNotEqual, CompletedFuture
}

public enum QueryKind { None, Scalar, Text, Device, DataType, Tensor, Integers }

/// <summary>Values inspected during graph specialization. Layout queries carry metadata only.
/// Tensor contents remain on the sender.</summary>
public readonly record struct QueryValue
{
    public QueryKind Kind { get; }
    public ScalarValue Scalar { get; }
    public string? Text { get; }
    public ModelDevice Device { get; }
    public TypeOperand Operand { get; }
    public TensorMetadata? Layout { get; }
    public System.Collections.Immutable.ImmutableArray<long> Integers { get; }

    public QueryValue(ScalarValue scalar)
    {
        Kind = QueryKind.Scalar;
        Scalar = scalar;
        Operand = new(scalar.Type, TypeSource.Scalar);
    }

    public QueryValue(string text) => (Kind, Text) = (QueryKind.Text, text);
    public QueryValue(ModelDevice device) => (Kind, Device) = (QueryKind.Device, device);
    public QueryValue(ScalarType type) => (Kind, Operand) = (QueryKind.DataType, new(type, default));
    public QueryValue(ScalarType type, bool rankZero) =>
        (Kind, Operand) = (QueryKind.Tensor, new(type, rankZero ? TypeSource.RankZero : TypeSource.Tensor));
    public QueryValue(TensorMetadata layout) : this(layout.Specification.Type, layout.Specification.Dimensions.IsEmpty)
        => Layout = layout;
    public QueryValue(ReadOnlySpan<long> integers)
    {
        if (integers.Length > 4096) throw new NotSupportedException("Too many sequence lengths.");
        Kind = QueryKind.Integers;
        Integers = [.. integers];
    }

    public static QueryValue Boolean(bool value) => new(new ScalarValue(value));
    public static QueryValue Integer(long value) => new(new ScalarValue(value));
}
