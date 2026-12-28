using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>FP32 Y = alpha op(A) op(B) + beta C with unidirectional broadcasting of C.</summary>
public sealed record Gemm : PortableOperation
{
    public bool TransposeLeft { get; }
    public bool TransposeRight { get; }
    public bool HasBias { get; }
    public float Alpha { get; }
    public float Beta { get; }

    public Gemm(bool transposeLeft, bool transposeRight, bool hasBias, float alpha = 1, float beta = 1)
        : base(OperationKind.Gemm)
    {
        if (!float.IsFinite(alpha) || !float.IsFinite(beta)) throw new InvalidDataException("Invalid GEMM scale.");
        (TransposeLeft, TransposeRight, HasBias, Alpha, Beta) = (transposeLeft, transposeRight, hasBias, alpha, beta);
    }

    public override bool Accepts(int inputs) => inputs == (HasBias ? 3 : 2);
}

public sealed record Gelu(bool Approximate = false) : PortableOperation(OperationKind.Gelu)
{
    public override bool Accepts(int inputs) => inputs == 1;
}

public sealed record Swish : PortableOperation
{
    public float Alpha { get; }
    public Swish(float alpha = 1) : base(OperationKind.Swish) =>
        Alpha = float.IsFinite(alpha) ? alpha : throw new InvalidDataException("Invalid Swish scale.");
    public override bool Accepts(int inputs) => inputs == 1;
}

/// <summary>Bounds are either scalar inputs or a pair of finite constants.</summary>
public sealed record Clip : PortableOperation
{
    public bool Minimum { get; }
    public bool Maximum { get; }

    public Clip(bool minimum, bool maximum) : base(OperationKind.Clip)
    {
        Minimum = minimum;
        Maximum = maximum;
    }

    public (float Lower, float Upper)? Bounds { get; }

    public Clip(float lower, float upper) : this(false, false)
    {
        if (!float.IsFinite(lower) || !float.IsFinite(upper) || lower > upper)
            throw new InvalidDataException("Invalid clipping interval.");
        Bounds = (lower, upper);
    }

    public override bool Accepts(int inputs) => inputs == 1 + (Minimum ? 1 : 0) + (Maximum ? 1 : 0);
}

public readonly record struct PoolAxis(long Kernel, long Stride, long Before, long After, long Dilation);

/// <summary>One to three spatial axes in NC... order. The output contains values only, with floor rounding.</summary>
public sealed record Pooling : SpatialPooling
{
    public bool IncludePad { get; }

    public Pooling(OperationKind kind, ReadOnlySpan<long> kernel, ReadOnlySpan<long> strides,
        ReadOnlySpan<long> padding, ReadOnlySpan<long> dilations, bool includePad = false)
        : base(kind, kernel, strides, padding, dilations)
    {
        if (kind is not (OperationKind.AveragePool or OperationKind.MaxPool) ||
            includePad && kind == OperationKind.MaxPool) throw new InvalidDataException("Invalid pooling mode.");
        IncludePad = includePad;
    }
}

public abstract record SpatialPooling : PortableOperation
{
    public ImmutableArray<PoolAxis> Axes { get; }

    private protected SpatialPooling(OperationKind kind, ReadOnlySpan<long> kernel, ReadOnlySpan<long> strides,
        ReadOnlySpan<long> padding, ReadOnlySpan<long> dilations) : base(kind)
    {
        int rank = kernel.Length;
        if (rank is < 1 or > 3 || !strides.IsEmpty && strides.Length != rank ||
            !dilations.IsEmpty && dilations.Length != rank ||
            !padding.IsEmpty && padding.Length != rank && padding.Length != rank * 2)
            throw new InvalidDataException("Invalid pooling parameters.");
        var axes = ImmutableArray.CreateBuilder<PoolAxis>(rank);
        for (int i = 0; i < rank; ++i)
        {
            long before = padding.IsEmpty ? 0 : padding[i];
            long after = padding.Length == rank * 2 ? padding[rank + i] : before;
            long stride = strides.IsEmpty ? 1 : strides[i];
            long dilation = dilations.IsEmpty ? 1 : dilations[i];
            if (kernel[i] is < 1 or > int.MaxValue || stride is < 1 or > int.MaxValue ||
                dilation is < 1 or > int.MaxValue || before < 0 || before >= kernel[i] ||
                after < 0 || after >= kernel[i])
                throw new InvalidDataException("Invalid pooling axis.");
            axes.Add(new(kernel[i], stride, before, after, dilation));
        }
        Axes = axes.MoveToImmutable();
    }

    public override bool Accepts(int inputs) => inputs == 1;

    public long[] OutputShape(ReadOnlySpan<long> input)
    {
        if (input.Length != Axes.Length + 2) throw new InvalidDataException("Invalid pooling rank.");
        var shape = input.ToArray();
        long elements = 1;
        for (int i = 0; i < Axes.Length; ++i)
        {
            var axis = Axes[i];
            elements = checked(elements * axis.Kernel);
            long difference = checked(shape[i + 2] + axis.Before + axis.After - 1 - (axis.Kernel - 1) * axis.Dilation);
            if (difference < 0 || elements > int.MaxValue) throw new InvalidDataException("Invalid pooling extent.");
            shape[i + 2] = difference / axis.Stride + 1;
        }
        return shape;
    }
}
