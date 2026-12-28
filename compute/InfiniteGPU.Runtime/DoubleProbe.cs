using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class DoubleProbe
{
    internal static ProbeKind Of(DoubleArithmetic op, ScalarType first, ScalarType second = ScalarType.Unknown) =>
        new(op.Kind, first, ScalarType.Float64) { PrecisionMethod = op.Function, RightPrecision = second };

    internal static IEnumerable<ProbeKind> Cases()
    {
        ScalarType[] types = [ScalarType.Float64, ScalarType.Float32, ScalarType.Int32, ScalarType.Int64];
        foreach (var first in types)
        {
            yield return Of(new(first == ScalarType.Float64 ? DoubleFunction.Copy : DoubleFunction.Convert), first);
            yield return Of(new(DoubleFunction.Base, 2), first);
            yield return Of(new(DoubleFunction.Exponent, 2), first);
            foreach (var second in types) yield return Of(new(DoubleFunction.Power), first, second);
        }
    }

    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        var op = new DoubleArithmetic(kind.PrecisionMethod!.Value,
            kind.PrecisionMethod is DoubleFunction.Base or DoubleFunction.Exponent ? 2 : 0);
        TensorSpec x = new(kind.Type, [side, side]);
        if (op.Function != DoubleFunction.Power) return new([x], [new(op, [0])], [1], 4L << 20);
        return new([x, new TensorSpec(kind.RightPrecision, [side])], [new(op, [0, 1])], [2], 4L << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var op = (DoubleArithmetic)program.Steps[0].Operation;
        var data = program.Values.Take(program.InputCount).Select(spec => new byte[spec.Bytes]).ToArray();
        byte[] expected = new byte[program.Values[^1].Bytes];
        var values = MemoryMarshal.Cast<byte, double>(expected);
        for (int i = 0; i < values.Length; ++i)
        {
            int v = ((i + (seed & 7)) % 9) - 4;
            Set(data[0], program.Values[0].Type, i, v);
            values[i] = op.Function switch
            {
                DoubleFunction.Base => Math.ScaleB(1, v),
                DoubleFunction.Power or DoubleFunction.Exponent => v * v,
                _ => v
            };
        }
        if (data.Length > 1)
            for (int i = 0; i < program.Values[1].Dimensions[0]; i++) Set(data[1], program.Values[1].Type, i, 2);
        return (data, expected);

        static void Set(byte[] buffer, ScalarType type, int i, int value)
        {
            switch (type)
            {
                case ScalarType.Float32: MemoryMarshal.Cast<byte, float>(buffer)[i] = value; break;
                case ScalarType.Float64: MemoryMarshal.Cast<byte, double>(buffer)[i] = value; break;
                case ScalarType.Int32: MemoryMarshal.Cast<byte, int>(buffer)[i] = value; break;
                default: MemoryMarshal.Cast<byte, long>(buffer)[i] = value; break;
            }
        }
    }
}
