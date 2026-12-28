using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class FactoryProbe
{
    internal static bool Supports(OperationKind kind) => SignalWindow.Supports(kind) ||
        kind is OperationKind.ConstantOfShape or OperationKind.MelWeightMatrix or
        OperationKind.Constant or OperationKind.Range or OperationKind.AxisRange or OperationKind.EyeLike or OperationKind.OneHot;

    internal static IEnumerable<ProbeKind> Cases(OperationKind kind)
    {
        if (SignalWindow.Supports(kind) || kind == OperationKind.MelWeightMatrix)
        {
            yield return new(kind, ScalarType.Float32, ScalarType.Float32);
            yield break;
        }
        if (kind is OperationKind.Constant or OperationKind.Range)
        {
            yield return new(kind, ScalarType.Float32, ScalarType.Float32);
            yield return new(kind, ScalarType.Float32, ScalarType.Int64);
            if (kind == OperationKind.Constant) yield return new(kind, ScalarType.Float32, ScalarType.Bool);
            yield break;
        }
        if (kind == OperationKind.OneHot)
        {
            foreach (var policy in Enum.GetValues<LabelPolicy>())
            {
                yield return new(kind, ScalarType.Int64, ScalarType.Int64) { Labels = policy };
                if (policy != LabelPolicy.Strict)
                    yield return new(kind, ScalarType.Int64, ScalarType.Float32) { Labels = policy };
            }
            yield break;
        }
        foreach (var type in new[] { ScalarType.Float32, ScalarType.Int64, ScalarType.Bool })
        {
            if (kind == OperationKind.EyeLike && type == ScalarType.Bool) continue;
            if (kind != OperationKind.AxisRange) yield return new(kind, type, ScalarType.Float32);
            yield return new(kind, type, ScalarType.Int64);
        }
    }

    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        var input = new TensorSpec(kind.Type, [side, 2]);
        const int budget = 1 << 20;
        if (kind.Operation == OperationKind.MelWeightMatrix)
        {
            // 1 + upper / 700 = 32. Each of five Mel steps doubles the shifted frequency.
            var bank = new MelFilterBank(3, side <= 8 ? 128 : 512, 44800, 0, 21700);
            return new([new(ScalarType.Float32, [])], [new(bank, [0])], [1], budget);
        }
        if (kind.Operation == OperationKind.OneHot)
        {
            var indicator = new CategoryIndicator(4, -1, kind.Labels);
            if (kind.Labels == LabelPolicy.Strict)
                return new([input], [new(indicator, [0])], [1], budget);
            return new([input, new(kind.Output, [2])], [new(indicator, [0, 1])], [2], budget);
        }
        PortableOperation operation = kind.Operation switch
        {
            OperationKind.HammingWindow => new SignalWindow(kind.Operation, side, true, 25f / 46, 21f / 46),
            OperationKind.KaiserWindow => new SignalWindow(kind.Operation, side, true, beta: 12),
            _ when SignalWindow.Supports(kind.Operation) => new SignalWindow(kind.Operation, side, true),
            OperationKind.Constant when kind.Output == ScalarType.Bool =>
                new TensorLiteral(ScalarType.Bool, [3], [1, 0, 1]),
            OperationKind.Constant when kind.Output == ScalarType.Int64 =>
                TensorLiteral.Integers([3], [17, long.MinValue, long.MaxValue]),
            OperationKind.Constant => TensorLiteral.Floats([3], [-.5f, 0, 3.25f]),
            OperationKind.Range => kind.Output == ScalarType.Int64
                ? new ArithmeticRange(3L, 3L - 2 * side, -2L) : new ArithmeticRange(-2f, -2f + side * .25f, .25f),
            OperationKind.ConstantOfShape => kind.Output == ScalarType.Int64
                ? new DenseFill([side, 3], (1L << 54) + 1) : new DenseFill([side, 3], -.375f),
            OperationKind.AxisRange => new AxisRange(0),
            OperationKind.EyeLike => new IdentityMatrix(-1, kind.Output),
            _ => throw new InvalidDataException()
        };
        return new([input], [new(operation, [0])], [1], budget);
    }

    // Double-precision reference independent of the provider's Horner expansion.
    internal static float Reference(SignalWindow window, int index)
    {
        if (window.Length == 1) return 1f;
        double position = (double)index / window.Denominator;
        double phase = 2 * Math.PI * position;
        return (float)(window.Kind switch
        {
            OperationKind.KaiserWindow => Bessel(window.Beta * Math.Sqrt(Math.Max(0, 4 * position * (1 - position)))) /
                Bessel(window.Beta),
            OperationKind.BartlettWindow => 1 - Math.Abs(2 * position - 1),
            OperationKind.BlackmanWindow => .42 - .5 * Math.Cos(phase) + .08 * Math.Cos(2 * phase),
            _ => window.Alpha - window.Beta * Math.Cos(phase)
        });

    }

    // Every probe stays within |x| <= 20, including Kaiser windows.
    internal static double Bessel(double x, bool first = false)
    {
        double total = first ? .5 * x : 1, term = total;
        for (int i = 1; i <= 80; ++i)
        {
            term *= x * x / (4 * i * (first ? i + 1 : i));
            total += term;
            if (Math.Abs(term) <= Math.Abs(total) * 1e-16) break;
        }
        return total;
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        byte[][] data = [.. program.Values.Take(program.InputCount).Select(s => new byte[s.Bytes])];
        var output = program.Values[^1];
        var result = new byte[output.Bytes];
        var op = program.Steps[0].Operation;
        if (op is CategoryIndicator indicator)
        {
            bool strict = indicator.Policy == LabelPolicy.Strict;
            if (!strict)
            {
                Write(data[1], 0, -3);
                Write(data[1], 1, 5);
            }
            var labels = MemoryMarshal.Cast<byte, long>(data[0]);
            for (int i = 0; i < labels.Length; ++i)
            {
                long n = ((long)seed + i) & 15;
                long label = labels[i] = strict ? n % 4 : n - 6;
                if (label < 0 && indicator.Policy == LabelPolicy.WrapNegative) label += 4;
                for (int j = 0; j < 4; ++j)
                    Write(result, i * 4 + j, strict ? j == label ? 1 : 0 : j == label ? 5 : -3);
            }
        }
        else if (op is MelFilterBank bank)
        {
            // floor((length + 1) * (2^i - 1) / 64), independently of Breakpoints().
            ReadOnlySpan<int> edges = bank.Length == 128 ? [0, 2, 6, 14, 30] : [0, 8, 24, 56, 120];
            var samples = MemoryMarshal.Cast<byte, float>(result);
            for (int band = 0; band < 3; ++band)
            for (int bin = edges[band]; bin < edges[band + 2]; ++bin)
                samples[bin * 3 + band] = bin < edges[band + 1]
                    ? (float)(bin - edges[band]) / (edges[band + 1] - edges[band])
                    : (float)(edges[band + 2] - bin) / (edges[band + 2] - edges[band + 1]);
        }
        else if (op is SignalWindow window)
        {
            var samples = MemoryMarshal.Cast<byte, float>(result);
            for (int i = 0; i < samples.Length; ++i) samples[i] = Reference(window, i);
        }
        else if (op is TensorLiteral)
        {
            if (output.Type == ScalarType.Bool) result = [1, 0, 1];
            else if (output.Type == ScalarType.Int64)
                result = MemoryMarshal.AsBytes(new long[] { 17, long.MinValue, long.MaxValue }.AsSpan()).ToArray();
            else result = MemoryMarshal.AsBytes(new float[] { -.5f, 0, 3.25f }.AsSpan()).ToArray();
        }
        else if (op is ArithmeticRange series)
        {
            for (int i = 0; i < series.Count; ++i)
            {
                if (series.Type == ScalarType.Int64) Write(result, i, 3L - 2 * i);
                else MemoryMarshal.Cast<byte, float>(result)[i] = -2f + i * .25f;
            }
        }
        else if (op is DenseFill)
        {
            if (output.Type == ScalarType.Int64) MemoryMarshal.Cast<byte, long>(result).Fill((1L << 54) + 1);
            else MemoryMarshal.Cast<byte, float>(result).Fill(-.375f);
        }
        else if (op is IdentityMatrix)
        {
            for (int row = 1; row < Math.Min(3, output.Dimensions[0]); ++row) Write(result, 2 * row + row - 1, 1);
        }
        else
        {
            var values = MemoryMarshal.Cast<byte, long>(result);
            for (int i = 0; i < values.Length; ++i) values[i] = i;
        }
        return (data, result);

        void Write(byte[] buffer, int index, long value)
        {
            if (output.Type == ScalarType.Int64) MemoryMarshal.Cast<byte, long>(buffer)[index] = value;
            else MemoryMarshal.Cast<byte, float>(buffer)[index] = value;
        }
    }
}
