using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Bounds and cost of pooling NCHW regions. No input values are cached across invocations.</summary>
internal sealed class RoiLayout
{
    private readonly RoiPooling _operation;
    private readonly int _batches;
    private readonly int _rows;
    private readonly long _gridHeight;
    private readonly long _gridWidth;

    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long Work { get; }

    internal RoiLayout(RoiPooling operation, TensorSpec image, TensorSpec boxes, TensorSpec? indices = null)
    {
        if (image.Type != ScalarType.Float32 || boxes.Type != image.Type ||
            image.Dimensions.AsSpan() is not [long batches, long channels, long height, long width] ||
            boxes.Dimensions.AsSpan() is not [long rows, long columns] ||
            columns != (operation.Interpolated ? 4 : 5) ||
            (operation.Interpolated
                ? indices is not { Type: ScalarType.Int64 } || indices.Dimensions.AsSpan() is not [long ids] || ids != rows
                : indices != null))
            throw new InvalidDataException("Mismatched ROI image, rectangles or batch indices.");

        _operation = operation;
        _batches = (int)batches;
        _rows = (int)rows;
        Output = new(image.Type, [rows, channels, operation.Height, operation.Width]);
        long bins = Output.Bytes / sizeof(float);
        checked
        {
            if (!operation.Interpolated)
            {
                // Outward rounding can add at most two visits per bin on each clipped axis.
                Work = 8 * bins + rows * channels * (height + 2L * operation.Height) * (width + 2L * operation.Width);
                return;
            }

            // Reserve the entire adaptive grid before dispatch. Include the interpolation halo on both edges.
            _gridHeight = Grid(height + 2, operation.Height);
            _gridWidth = Grid(width + 2, operation.Width);
            long samples = _gridHeight * _gridWidth;
            // Each bilinear sample precomputes four int64 offsets and FP32 weights shared by channels.
            Workspace = bins / channels * samples * (4 * sizeof(long) + 4 * sizeof(float));
            Work = bins * (8 * samples + 1);
        }

        long Grid(long extent, int binsPerAxis) => operation.SamplingRatio > 0
            ? operation.SamplingRatio : (extent + binsPerAxis - 1) / binsPerAxis;
    }

    internal void Validate(IRegionInputs inputs, int regions, int indices, CancellationToken cancellation)
    {
        int stride = _operation.Interpolated ? 4 : 5;
        if (regions >= inputs.Count || inputs[regions].Length != _rows * stride * sizeof(float) ||
            _operation.Interpolated && (indices >= inputs.Count || inputs[indices].Length != _rows * sizeof(long)))
            throw new InvalidDataException("Missing ROI coordinates or batch indices.");
        var boxes = MemoryMarshal.Cast<byte, float>(inputs[regions]);
        ReadOnlySpan<long> ids = _operation.Interpolated ? MemoryMarshal.Cast<byte, long>(inputs[indices]) : [];
        for (int i = 0; i < _rows; i++)
        {
            if ((i & 255) == 0) cancellation.ThrowIfCancellationRequested();
            int start = i * stride;
            if (_operation.Interpolated)
            {
                if ((ulong)ids[i] >= (ulong)_batches) throw new InvalidDataException("Invalid ROI batch index.");
            }
            else
            {
                double id = boxes[start++];
                if (!double.IsFinite(id) || id != Math.Truncate(id) || id < 0 || id >= _batches)
                    throw new InvalidDataException("Expected an integral ROI batch index in range.");
            }

            CheckAxis(boxes[start], boxes[start + 2], _operation.Width, _gridWidth);
            CheckAxis(boxes[start + 1], boxes[start + 3], _operation.Height, _gridHeight);
        }
    }

    private void CheckAxis(float first, float last, int count, long grid)
    {
        float shift = _operation.HalfPixel ? .5f : 0;
        float start = first * _operation.Scale - shift;
        float end = last * _operation.Scale - shift;
        // Bound both the rounded native int coordinates and the subsequent span and bin additions.
        const int limit = int.MaxValue / 4;
        if (!(first <= last && start >= -limit && end <= limit))
            throw new InvalidDataException("ROI coordinates must be finite, ordered and representable.");
        if (!_operation.Interpolated || _operation.SamplingRatio != 0) return;
        float length = _operation.HalfPixel ? end - start : MathF.Max(1f, end - start);
        if (MathF.Ceiling(length / count) > (double)grid)
            throw new NotSupportedException("The adaptive ROI sampling grid exceeds the reserved workspace.");
    }
}
