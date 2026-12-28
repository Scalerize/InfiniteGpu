using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

public enum PaddingMode { Explicit, SameUpper, SameLower, Valid }

public readonly record struct WindowAxis(long Stride, long Dilation, long Before, long After)
{
    internal long Output(long input, long kernel, PaddingMode mode)
    {
        if (input < 1 || kernel < 1 || Stride < 1 || Dilation < 1 || Before < 0 || After < 0 ||
            mode != PaddingMode.Explicit && (Before != 0 || After != 0))
            throw new InvalidDataException("Invalid convolution window.");
        checked
        {
            long effective = (kernel - 1) * Dilation + 1;
            if (mode is PaddingMode.SameUpper or PaddingMode.SameLower)
                return (input - 1) / Stride + 1;
            long extent = input + Before + After - effective;
            return extent < 0 ? throw new InvalidDataException("Empty convolution output.") : extent / Stride + 1;
        }
    }
}

/// <summary>Channel-first convolution windows shared by all source formats.</summary>
public abstract record ConvolutionOperation : PortableOperation
{
    public long Groups { get; }
    public PaddingMode Padding { get; }
    public ImmutableArray<WindowAxis> Axes { get; }
    public bool HasBias { get; }
    public override bool Accepts(int inputs) => inputs == (HasBias ? 3 : 2);
    internal ImmutableArray<long> KernelShape { get; }

    private protected ConvolutionOperation(OperationKind kind, int rank, long groups, bool hasBias,
        ReadOnlySpan<long> strides, ReadOnlySpan<long> padding, ReadOnlySpan<long> dilation,
        PaddingMode mode, ReadOnlySpan<long> kernelShape) : base(kind)
    {
        if (!kernelShape.IsEmpty && (kernelShape.Length != rank || kernelShape.ContainsAnyExceptInRange(1L, (long)int.MaxValue)))
            throw new InvalidDataException("Invalid convolution kernel.");
        KernelShape = [.. kernelShape];
        if (rank is < 1 or > 3 || groups < 1 || !Enum.IsDefined(mode) ||
            !strides.IsEmpty && strides.Length != rank || !dilation.IsEmpty && dilation.Length != rank ||
            !padding.IsEmpty && padding.Length != rank && padding.Length != 2 * rank ||
            !padding.IsEmpty && mode != PaddingMode.Explicit)
            throw new InvalidDataException("Invalid convolution dimensions.");
        Groups = groups;
        Padding = mode;
        HasBias = hasBias;
        var axes = ImmutableArray.CreateBuilder<WindowAxis>(rank);
        for (int i = 0; i < rank; i++)
        {
            long begin = padding.IsEmpty ? 0 : padding[i];
            var axis = new WindowAxis(strides.IsEmpty ? 1 : strides[i], dilation.IsEmpty ? 1 : dilation[i],
                begin, padding.Length == rank * 2 ? padding[rank + i] : begin);
            if (axis.Stride < 1 || axis.Dilation < 1 || axis.Before < 0 || axis.After < 0)
                throw new InvalidDataException("Invalid stride, dilation or padding.");
            axes.Add(axis);
        }
        Axes = axes.MoveToImmutable();
    }

    public abstract long[] OutputShape(ReadOnlySpan<long> input, ReadOnlySpan<long> filter);

    private protected void ValidateShape(ReadOnlySpan<long> input, ReadOnlySpan<long> filter)
    {
        if (input.Length != Axes.Length + 2 || filter.Length != input.Length ||
            input[0] < 0 || input[1] < 1 || filter[0] < 1 || filter[1] < 1 ||
            !KernelShape.IsEmpty && !filter[2..].SequenceEqual(KernelShape.AsSpan()))
            throw new InvalidDataException("Mismatched convolution dimensions.");
    }
}

/// <summary>Channel-first input and output. Filter axes are output, input per group, spatial.</summary>
public sealed record Convolution : ConvolutionOperation
{
    public Convolution(int rank, long groups, bool hasBias, ReadOnlySpan<long> strides,
        ReadOnlySpan<long> padding, ReadOnlySpan<long> dilation, PaddingMode mode = PaddingMode.Explicit,
        ReadOnlySpan<long> kernelShape = default)
        : base(OperationKind.Conv, rank, groups, hasBias, strides, padding, dilation, mode, kernelShape) { }

    public override long[] OutputShape(ReadOnlySpan<long> input, ReadOnlySpan<long> filter)
    {
        ValidateShape(input, filter);
        if (filter[0] % Groups != 0 || input[1] != checked(filter[1] * Groups))
            throw new InvalidDataException("Mismatched convolution dimensions.");
        var shape = new long[input.Length];
        shape[0] = input[0];
        shape[1] = filter[0];
        for (int i = 0; i < Axes.Length; i++)
            shape[i + 2] = Axes[i].Output(input[i + 2], filter[i + 2], Padding);
        return shape;
    }
}

/// <summary>Filter axes are input, output per group, spatial. Output padding extends the high end of each axis.</summary>
public sealed record TransposedConvolution : ConvolutionOperation
{
    public ImmutableArray<long> OutputPadding { get; }
    public ImmutableArray<long> RequestedShape { get; }

    public TransposedConvolution(int rank, long groups, bool hasBias, ReadOnlySpan<long> strides,
        ReadOnlySpan<long> padding, ReadOnlySpan<long> dilation, ReadOnlySpan<long> outputPadding,
        PaddingMode mode = PaddingMode.Explicit, ReadOnlySpan<long> outputShape = default,
        ReadOnlySpan<long> kernelShape = default)
        : base(OperationKind.ConvTranspose, rank, groups, hasBias, strides, padding, dilation, mode, kernelShape)
    {
        if (!outputShape.IsEmpty && (outputShape.Length != rank || outputShape.ContainsAnyExceptInRange(1L, (long)int.MaxValue)) ||
            !outputPadding.IsEmpty && outputPadding.Length != rank)
            throw new InvalidDataException("Invalid transposed convolution dimensions.");
        for (int i = 0; i < outputPadding.Length; i++)
            if (outputPadding[i] < 0 || outputPadding[i] >= Math.Max(Axes[i].Stride, Axes[i].Dilation))
                throw new InvalidDataException("Invalid transposed convolution output padding.");
        OutputPadding = outputPadding.IsEmpty ? ImmutableArray.CreateRange(Enumerable.Repeat(0L, rank)) : [.. outputPadding];
        RequestedShape = [.. outputShape];
    }

    public override long[] OutputShape(ReadOnlySpan<long> input, ReadOnlySpan<long> filter)
    {
        ValidateShape(input, filter);
        if (input[1] != filter[0] || filter[0] % Groups != 0)
            throw new InvalidDataException("Mismatched transposed convolution channels.");
        var result = new long[input.Length];
        result[0] = input[0];
        result[1] = checked(filter[1] * Groups);
        checked
        {
            for (int i = 0; i < Axes.Length; i++)
            {
                var axis = Axes[i];
                long spatial = input[i + 2], kernel = filter[i + 2];
                if (spatial < 1 || kernel < 1) throw new InvalidDataException("Invalid spatial dimension.");
                long full = (spatial - 1) * axis.Stride + (kernel - 1) * axis.Dilation + 1 + OutputPadding[i];
                long extent = !RequestedShape.IsEmpty ? RequestedShape[i] :
                    Padding is PaddingMode.SameUpper or PaddingMode.SameLower ? spatial * axis.Stride :
                    full - axis.Before - axis.After;
                if (extent < 1 || extent > full)
                    throw new InvalidDataException("Invalid transposed convolution output.");
                result[i + 2] = extent;
            }
        }
        return result;
    }
}
