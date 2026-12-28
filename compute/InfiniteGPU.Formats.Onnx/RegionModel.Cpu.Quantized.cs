using System.Globalization;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    // The existing NPY wire carries packed storage with its own scale and zero point.
    // Rank and signedness belong to the typed graph, never to the tensor's contents.
    private static string AffinePort(TensorSpec spec)
    {
        string type = spec.Type == ScalarType.Int8 ? "QINT8" : "QUINT8";
        if (spec.ChannelAxis is { } axis) type += "_AXIS:" + axis.ToString(CultureInfo.InvariantCulture);
        return type + ":" + string.Join(",", spec.Dimensions.Select(n => n.ToString(CultureInfo.InvariantCulture)));
    }

    private static TensorSpec ReadAffinePort(string label, long length)
    {
        if (label.Length > 112) throw InvalidCpuProgram();
        int split = label.IndexOf(':');
        if (split <= 0) throw InvalidCpuProgram();
        string type = label[..split];
        bool signed = type is "QINT8" or "QINT8_AXIS";
        if (!signed && type is not ("QUINT8" or "QUINT8_AXIS")) throw InvalidCpuProgram();
        var dims = label.AsSpan(split + 1);
        int? axis = null;
        if (type.EndsWith("_AXIS", StringComparison.Ordinal))
        {
            split = dims.IndexOf(':');
            if (split <= 0 || !int.TryParse(dims[..split], NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                index is < 0 or > 7) throw InvalidCpuProgram();
            axis = index;
            dims = dims[(split + 1)..];
        }
        Span<long> sizes = stackalloc long[8];
        int rank = 0;
        if (!dims.IsEmpty)
        {
            foreach (Range range in dims.Split(','))
            {
                if (rank == sizes.Length ||
                    !long.TryParse(dims[range], NumberStyles.None, CultureInfo.InvariantCulture, out long n) ||
                    n is <= 0 or > int.MaxValue) throw InvalidCpuProgram();
                sizes[rank++] = n;
            }
        }
        var result = new TensorSpec(signed ? ScalarType.Int8 : ScalarType.UInt8, sizes[..rank],
            affineQuantized: true, channelAxis: axis);
        if (result.Bytes != length) throw InvalidCpuProgram();
        return result;
    }

    private static long[] QuantizedFields(QuantizedTensorOperation op)
    {
        int rank = op.Windows?.Axes.Length ?? 0;
        var fields = new long[8 + rank * 4];
        fields[0] = (int)op.Function;
        fields[1] = Flag(op.Signed);
        fields[2] = BitConverter.DoubleToInt64Bits(op.Scale);
        fields[3] = op.ZeroPoint;
        fields[4] = BitConverter.DoubleToInt64Bits(op.Epsilon);
        fields[5] = op.ChannelAxis ?? -1;
        fields[6] = op.ParameterIndex ?? -1;
        fields[7] = op.ParameterCount;
        for (int i = 0; i < rank; ++i)
        {
            var axis = op.Windows!.Axes[i];
            fields[8 + i] = axis.Kernel;
            fields[8 + rank + i] = axis.Stride;
            fields[8 + 2 * rank + i] = axis.Before;
            fields[8 + 3 * rank + i] = axis.Dilation;
        }
        return fields;
    }

    private static QuantizedTensorOperation ReadQuantized(long[] fields)
    {
        if (fields.Length is not (8 or 12 or 16 or 20)) throw InvalidCpuProgram();
        var data = fields.AsSpan(8);
        int rank = data.Length / 4;
        var pool = rank == 0 ? null : new Pooling(OperationKind.MaxPool, data[..rank],
            data.Slice(rank, rank), data.Slice(2 * rank, rank), data[(3 * rank)..]);
        return new QuantizedTensorOperation((AffineFunction)Int(fields[0]), Flag(fields[1]),
            BitConverter.Int64BitsToDouble(fields[2]), Int(fields[3]), BitConverter.Int64BitsToDouble(fields[4]), pool,
            fields[5] == -1 ? null : Int(fields[5]), fields[6] == -1 ? null : Int(fields[6]), Int(fields[7]));
    }
}
