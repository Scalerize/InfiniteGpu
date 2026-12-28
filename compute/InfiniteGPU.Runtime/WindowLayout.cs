using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>The index list has one entry per position within the window, independent
/// of the batch and channels. Bound it before the ONNX writer allocates any data.</summary>
public sealed class WindowLayout
{
    public TensorSpec Original { get; }
    public TensorSpec Windows { get; }
    public TensorSpec Output { get; }
    public int Axis { get; }
    public int Count => (int)Windows.Dimensions[Axis];
    public bool Transpose { get; }
    public long Workspace { get; }
    public long Work => (Workspace + Output.Bytes) / sizeof(float);

    public WindowLayout(SlidingWindow window, TensorSpec input)
    {
        Original = window.Reverse ? new(ScalarType.Float32, window.OriginalShape.AsSpan()) : input;
        int rank = Original.Dimensions.Length;
        if (input.Type != ScalarType.Float32 || rank is < 1 or > 31 || window.Axis < -rank || window.Axis >= rank)
            throw new InvalidDataException("Invalid window axis, rank or element type.");
        Axis = (int)(window.Axis < 0 ? window.Axis + rank : window.Axis);
        long length = Original.Dimensions[Axis];
        if (length < window.Size) throw new InvalidDataException("The selected window does not fit its axis.");
        long count = 1 + (length - window.Size) / window.Step;
        long indices = count * window.Size;
        // The compiled index initializer is shared across the other axes.
        if (indices > 262144) throw new NotSupportedException("Window indices exceed the 2 MiB constant limit.");
        long[] dimensions = [.. Original.Dimensions, window.Size];
        dimensions[Axis] = count;
        Windows = new(ScalarType.Float32, dimensions);
        if (window.Reverse && !Windows.Matches(input))
            throw new InvalidDataException("Window gradient does not match the forward layout.");
        Output = window.Reverse ? Original : Windows;
        Transpose = window.Reverse ? rank > 1 : Axis != rank - 1;
        Workspace = checked(indices * sizeof(long)
            + (Transpose ? Windows.Bytes : 0)
            + (window.Reverse ? rank * sizeof(long) + (long)Original.Bytes : 0)
            + (window.Reverse && Axis != 0 ? Original.Bytes : 0));
    }
}
