using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Use one spatial index table for the whole batch. A flattened
/// reduction preserves joint corner contributions in row-major order.</summary>
public sealed class PaddingGradientLayout
{
    private readonly PaddingGradient _op;
    private readonly TensorSpec _padded;
    public TensorSpec Source { get; }
    public int Planes { get; }
    public int PaddedVolume { get; }
    public int Volume { get; }
    public long Workspace { get; }
    public long Work => (Workspace + Source.Bytes) / sizeof(float);

    public PaddingGradientLayout(PaddingGradient op, TensorSpec padded, TensorSpec source)
    {
        var target = op.Padding.OutputShape(source.Dimensions.AsSpan());
        if (padded.Type != ScalarType.Float32 || source.Type != ScalarType.Float32 ||
            !padded.Dimensions.AsSpan().SequenceEqual(target))
            throw new InvalidDataException("The cotangent does not match the padded shape.");
        _op = op;
        _padded = padded;
        Source = source;
        int planes = 1;
        for (int i = 0; i < target.Length - op.SpatialRank; ++i) planes = checked(planes * (int)target[i]);
        Planes = planes;
        Volume = source.Bytes / sizeof(float) / planes;
        PaddedVolume = padded.Bytes / sizeof(float) / planes;
        if (PaddedVolume > (2 << 20) / sizeof(long))
            throw new NotSupportedException("The padding index table exceeds two MiB.");
        // Flatten and transpose the updates, allocate and scatter into a zero
        // matrix, then restore its layout. Charge all three shape tensors too.
        Workspace = 2L * padded.Bytes + 3L * source.Bytes +
            (PaddedVolume + 4L + source.Dimensions.Length) * sizeof(long);
    }

    public long SourceIndex(int position)
    {
        if ((uint)position >= PaddedVolume) throw new ArgumentOutOfRangeException(nameof(position));
        long offset = 0, stride = 1;
        int rank = Source.Dimensions.Length;
        for (int i = rank - 1; i >= rank - _op.SpatialRank; --i)
        {
            long length = Source.Dimensions[i];
            int width = (int)_padded.Dimensions[i];
            long cell = position % width - _op.Padding.Pads[i];
            position /= width;
            long source = _op.Padding.Mode == BorderMode.Edge ? Math.Clamp(cell, 0, length - 1)
                : cell < 0 ? -cell : cell >= length ? 2 * (length - 1) - cell : cell;
            offset += source * stride;
            stride *= length;
        }
        return offset;
    }
}
