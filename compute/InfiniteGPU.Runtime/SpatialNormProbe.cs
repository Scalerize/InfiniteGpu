using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class SpatialNormProbe
{
    internal static bool Supports(OperationKind kind) => kind is OperationKind.LRN or OperationKind.LpNormalization
        or OperationKind.MeanVarianceNormalization or OperationKind.LpPool or OperationKind.GlobalLpPool;

    internal static int Order(PortableOperation op) => op switch
    {
        LpNormalization vector => (int)vector.Order,
        LpPooling pool => (int)pool.Order,
        GlobalLpPooling global => (int)global.Order,
        _ => 0
    };

    internal static IEnumerable<ProbeKind> Cases(OperationKind op)
    {
        var key = new ProbeKind(op, ScalarType.Float32);
        if (op is OperationKind.LRN or OperationKind.MeanVarianceNormalization)
        {
            yield return key;
            yield break;
        }
        int maximum = op == OperationKind.LpNormalization ? 2 : 8;
        for (int p = 1; p <= maximum; ++p) yield return key with { NormOrder = p };
    }

    internal static TensorRegion Build(ProbeKind key, int side)
    {
        int p = key.NormOrder == 0 ? 2 : key.NormOrder;
        PortableOperation op = key.Operation switch
        {
            OperationKind.LRN => new LocalResponseNormalization(3, .375f, .75f, 1.25f),
            OperationKind.LpNormalization => new LpNormalization(-1, p),
            OperationKind.MeanVarianceNormalization => new MeanVarianceNormalization([0, 2, 3]),
            OperationKind.LpPool => new LpPooling([2, 2], [2, 2], [], [], p),
            OperationKind.GlobalLpPool => new GlobalLpPooling(p),
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };
        int n = Math.Clamp(side, 4, 128);
        return new([new(ScalarType.Float32, [1, 3, n, n])], [new(op, [0])], [1], 4 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        int n = (int)program.Values[0].Dimensions[^1], plane = n * n;
        var source = new float[3 * plane];
        var output = new float[program.Values[1].Bytes / sizeof(float)];
        var op = program.Steps[0].Operation;
        for (int i = 0; i < source.Length; i++)
            source[i] = ((i * 13 + seed % 29 + 29) % 29 - 14) / 8f;

        switch (op)
        {
            case LocalResponseNormalization:
                for (int i = 0; i < source.Length; ++i)
                {
                    double sum = 0;
                    for (int j = i - plane; j <= i + plane; j += plane)
                        if ((uint)j < source.Length) sum += source[j] * source[j];
                    output[i] = (float)(source[i] / Math.Pow(1.25 + .125 * sum, .75));
                }
                break;
            case MeanVarianceNormalization:
                for (int start = 0; start < source.Length; start += plane)
                {
                    double mean = 0, variance = 0;
                    for (int j = start; j < start + plane; j++) mean += source[j];
                    mean /= plane;
                    for (int j = start; j < start + plane; j++) variance += Math.Pow(source[j] - mean, 2);
                    double std = Math.Sqrt(variance / plane) + 1e-9;
                    for (int j = start; j < start + plane; j++) output[j] = (float)((source[j] - mean) / std);
                }
                break;
            case LpNormalization:
                Array.Clear(source, 0, n);
                for (int start = n; start < source.Length; start += n)
                {
                    double divisor = Norm(start, 1, n);
                    for (int j = start; j < start + n; j++) output[j] = (float)(source[j] / divisor);
                }
                break;
            case LpPooling:
                int width = n / 2;
                for (int i = 0; i < output.Length; i++)
                {
                    int start = i / (width * width) * plane + i / width % width * 2 * n + i % width * 2;
                    output[i] = (float)Norm(start, 2, 2);
                }
                break;
            case GlobalLpPooling:
                for (int c = 0; c < output.Length; c++) output[c] = (float)Norm(c * plane, n, n);
                break;
            default:
                throw new InvalidDataException("Unknown normalization probe.");
        }

        return ([MemoryMarshal.AsBytes(source.AsSpan()).ToArray()], MemoryMarshal.AsBytes(output.AsSpan()).ToArray());

        double Norm(int first, int height, int width)
        {
            int p = Order(op);
            double sum = 0;
            for (int r = 0; r < height; ++r)
                for (int c = 0; c < width; ++c)
                    sum += Math.Pow(Math.Abs(source[first + r * n + c]), p);
            return Math.Pow(sum, 1d / p);
        }
    }
}
