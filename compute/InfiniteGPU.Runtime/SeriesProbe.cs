using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class SeriesProbe
{
    internal static TensorRegion Build(OperationKind kind, int side, bool bytes = false, bool selectionGradient = false)
    {
        var op = kind switch
        {
            OperationKind.SumToSize => new TensorSeries(kind, dimensions: [side]),
            OperationKind.CountNonZero or OperationKind.ReduceXor => new TensorSeries(kind, dimensions: [1]),
            OperationKind.NonZeroStatic => new TensorSeries(kind, count: side, fill: -2),
            OperationKind.ValueSelectionGradient => new TensorSeries(kind, dimensions: [side, side]),
            OperationKind.MaskedScatterGradient => new TensorSeries(kind, dimensions: [side, side]),
            OperationKind.MaskedScatter => new TensorSeries(kind, variant: selectionGradient),
            OperationKind.MaskScale => new TensorSeries(kind, scale: .5f, variant: bytes),
            _ => new TensorSeries(kind)
        };
        var inputs = new TensorSpec[op.Accepts(3) ? 3 : op.Accepts(2) ? 2 : 1];
        for (int i = 0; i < inputs.Length; ++i)
        {
            ScalarType dtype = i != 1 ? ScalarType.Float32 : kind switch
            {
                OperationKind.TakeFlat or OperationKind.PutFlat or OperationKind.ValueSelectionGradient => ScalarType.Int64,
                OperationKind.MaskScale when bytes => ScalarType.UInt8,
                OperationKind.MaskedScatter or OperationKind.MaskedScatterGradient or OperationKind.MaskScale => ScalarType.Bool,
                _ => ScalarType.Float32
            };
            inputs[i] = new(dtype, kind == OperationKind.ValueSelectionGradient ? [side] :
                selectionGradient && i == 2 ? [(long)side * side] : [side, side]);
        }
        return new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var kind = program.Steps[0].Operation.Kind;
        int n = (int)program.Values[0].Dimensions[0];
        var inputs = new byte[program.InputCount][];
        var expected = new byte[program.Values[^1].Bytes];
        float level = (seed & 1) == 0 ? 1 : -2;
        for (int i = 0; i < inputs.Length; ++i)
        {
            var spec = program.Values[i];
            var bytes = inputs[i] = new byte[spec.Bytes];
            if (spec.Type == ScalarType.Int64)
            {
                var idx = MemoryMarshal.Cast<byte, long>(bytes);
                for (int j = 0; j < idx.Length; ++j) idx[j] = idx.Length - 1 - j;
            }
            else if (spec.Type == ScalarType.Bool) bytes.AsSpan().Fill(1);
            else if (spec.Type == ScalarType.UInt8) bytes.AsSpan().Fill(3);
            else MemoryMarshal.Cast<byte, float>(bytes).Fill(i == 0 ? level : 1);
        }

        if (kind == OperationKind.CountNonZero) MemoryMarshal.Cast<byte, long>(expected).Fill(n);
        else if (kind == OperationKind.ReduceXor)
        {
            // Alternating signs with a distinct final element also exercise odd tails.
            var words = MemoryMarshal.Cast<byte, ulong>(expected);
            var cells = MemoryMarshal.Cast<byte, float>(inputs[0]);
            for (int i = 0; i < cells.Length; ++i)
            {
                float value = cells[i] = level * (i % 5 - 2);
                words[i / n] ^= BitConverter.DoubleToUInt64Bits(value);
            }
        }
        else if (kind == OperationKind.NonZeroStatic)
        {
            var coordinates = MemoryMarshal.Cast<byte, long>(expected);
            for (int i = 0; i < n; ++i) coordinates[2 * i + 1] = i;
        }
        else
        {
            var target = MemoryMarshal.Cast<byte, float>(expected);
            for (int i = 0; i < target.Length; ++i)
                target[i] = kind switch
                {
                    OperationKind.LogCumSumExp => level + MathF.Log(i % n + 1),
                    OperationKind.CumProdGradient => level * (n - i % n),
                    OperationKind.Trapezoid => level * (n - 1),
                    OperationKind.CumTrapezoid => level * (i % (n - 1) + 1),
                    OperationKind.Difference => 0,
                    OperationKind.SumToSize => level * n,
                    OperationKind.TakeFlat or OperationKind.MaskedScatterGradient => level,
                    OperationKind.PutFlat or OperationKind.MaskedScatter => 1,
                    OperationKind.MaskScale => (program.Values[1].Type == ScalarType.UInt8 ? 1.5f : .5f) * level,
                    OperationKind.ValueSelectionGradient => i / n == n - 1 - i % n ? level : 0,
                    _ => throw new InvalidDataException("A series probe requires a reference.")
                };
        }
        return (inputs, expected);
    }
}
