using System;
using System.Buffers.Binary;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Bound adaptive RoiAlign grids without keeping source coordinates in a cached plan.</summary>
internal sealed record RegionBounds(double Width, double Height, double Magnitude)
{
    private const int MaximumRegions = 4096;

    internal static RegionBounds? Inspect<T>(Tensor<T> tensor)
    {
        if (tensor.Dimensions is not [> 0 and <= MaximumRegions, 4]) return null;
        return tensor switch
        {
            Tensor<float> values => Read((int)values.Length, values, static (data, i) => data.GetValue(i)),
            Tensor<double> values => Read((int)values.Length, values, static (data, i) => data.GetValue(i)),
            _ => null
        };
    }

    internal static RegionBounds? Inspect(TensorProto tensor)
    {
        if (tensor.Dims is not [> 0 and <= MaximumRegions, 4] || tensor.DataType is not (1 or 11)) return null;
        return Read((int)tensor.Dims[0] * 4, tensor, static (tensor, i) =>
        {
            var bytes = tensor.RawData.Span;
            if (tensor.DataType == 1)
                return bytes.IsEmpty ? tensor.FloatData[i] : BinaryPrimitives.ReadSingleLittleEndian(bytes[(i * 4)..]);
            return bytes.IsEmpty ? tensor.DoubleData[i] : BinaryPrimitives.ReadDoubleLittleEndian(bytes[(i * 8)..]);
        });
    }

    private static RegionBounds? Read<T>(int count, T source, Func<T, int, double> read)
    {
        double width = 0, height = 0, magnitude = 0;
        for (int i = 0; i < count; i += 4)
        {
            double x0 = read(source, i), y0 = read(source, i + 1), x1 = read(source, i + 2), y1 = read(source, i + 3);
            if (!(x0 <= x1 && y0 <= y1)) return null;
            width = Math.Max(width, x1 - x0);
            height = Math.Max(height, y1 - y0);
            magnitude = Math.Max(magnitude, Math.Max(Math.Max(Math.Abs(x0), Math.Abs(x1)),
                Math.Max(Math.Abs(y0), Math.Abs(y1))));
        }
        return double.IsFinite(width + height + magnitude) ? new(width, height, magnitude) : null;
    }

    internal long Samples(int type, double scale, long height, long width)
    {
        // The native kernel scales the endpoints, subtracts a possible half-pixel
        // offset, subtracts the endpoints and divides by the pooled dimension.
        double range = Magnitude * scale;
        if (!(scale > 0) || !double.IsFinite(scale) ||
            range > (type == 1 ? float.MaxValue : double.MaxValue) / 4) throw new OverflowException();
        double margin = (range + 1) * (type == 1 ? 2e-6 : 4e-15);
        long Extent(double span, long pooled) =>
            checked((long)Math.Ceiling(Math.Max(1, span * scale + margin) / pooled));
        return checked(Extent(Width, width) * Extent(Height, height));
    }
}
