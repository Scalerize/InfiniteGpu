using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static long[] HistogramFields(Histogram op) =>
        [(int)op.Method, Flag(op.CoordinateRows), Flag(op.Weighted), Flag(op.Density), op.EdgeAxis,
            BitConverter.SingleToInt32Bits(op.Minimum), BitConverter.SingleToInt32Bits(op.Maximum), ..op.Bins];

    private static Histogram ReadHistogram(ReadOnlySpan<long> fields)
    {
        if (fields.Length is < 8 or > 15) throw InvalidCpuProgram();
        return new((HistogramMethod)Int(fields[0]), fields[7..], Flag(fields[1]), Flag(fields[2]), Flag(fields[3]),
            Int(fields[4]), BitConverter.Int32BitsToSingle(Int(fields[5])), BitConverter.Int32BitsToSingle(Int(fields[6])));
    }
}
