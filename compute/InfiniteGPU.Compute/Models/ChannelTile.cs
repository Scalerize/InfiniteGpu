using System.Numerics;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>Channel-packed matrices read a strip across every output, which may be as wide as
/// the vocabulary. The same geometry sizes the worker's byte buffer and the planner's reservation.</summary>
internal readonly record struct ChannelTile(int Rows, int Bytes)
{
    internal static ChannelTile For(GroupedPacking format, int inputs, int outputs, bool multiply)
    {
        checked
        {
            long indexes = format.Indexed ? 2 * sizeof(int) : 0;
            int rows = (int)Math.Min(inputs, Math.Max(1L,
                PipelinePlanner.ConversionBufferBytes / ((long)sizeof(float) * outputs + indexes)));
            // A strip can start inside a word. Among supported bit widths only 3 fails
            // to divide 32, so its first bit can be at offset 31.
            int shift = 32 - (format.Bits == 3 ? 1 : format.Bits);
            long codes = format.Order == PackingOrder.AwqGemm
                ? rows * (long)outputs * format.Bits / 8
                : ((long)rows * format.Bits + shift + 31) / 32 * outputs * sizeof(int);
            long bytes = codes + rows * indexes + (multiply ? 3L : 2L) * sizeof(float) * outputs;
            return bytes <= Array.MaxLength ? new(rows, (int)bytes) :
                throw new NotSupportedException("A packed channel row exceeds the platform buffer size.");
        }
    }

    // ArrayPool rents whole buckets. The array can coexist with the decoded tensor and
    // the copy on the target device. A direct matvec only needs its accumulation buffer.
    internal long PooledBytes => Math.Max(16U, BitOperations.RoundUpToPowerOf2((uint)Bytes));
}

internal readonly record struct ChannelWorkspace(int Layer, long Loading, long Streaming)
{
    internal static ChannelWorkspace ByteRows(int layer, GroupedPacking packing, TensorShape logical)
    {
        long columns = logical.Dimensions[^1];
        long factors = 1 + (columns - 1) / packing.GroupSize;
        long stride = columns + factors * (packing.ScaleType == "F32" ? 4 : 2);
        if (stride > Array.MaxLength)
            throw new NotSupportedException("An encoded matrix row exceeds the platform buffer size.");
        long pooled = Math.Max(PipelinePlanner.ConversionBufferBytes,
            (long)BitOperations.RoundUpToPowerOf2((uint)stride));
        long decoded = Math.Max(PipelinePlanner.ConversionBufferBytes, columns * sizeof(float));
        return new(layer, pooled + decoded, pooled + 2 * decoded);
    }

    internal static ChannelWorkspace Measure(int layer, GroupedPacking packing, TensorShape logical)
    {
        int inputs = checked((int)logical.Dimensions[1]), outputs = checked((int)logical.Dimensions[0]);
        long row = (long)outputs * sizeof(float);
        long height = Math.Min(inputs, Math.Max(1L, PipelinePlanner.ConversionBufferBytes / row));
        long decoded = height * row;
        long source = ChannelTile.For(packing, (int)height, outputs, false).PooledBytes;
        long vector = ChannelTile.For(packing, inputs, outputs, true).PooledBytes;
        return new(layer, source + decoded, Math.Max(source + 2 * decoded, vector));
    }

    internal bool NeedsAdditionalSpace => Loading > 2L * PipelinePlanner.ConversionBufferBytes ||
        Streaming > 3L * PipelinePlanner.ConversionBufferBytes;
}
