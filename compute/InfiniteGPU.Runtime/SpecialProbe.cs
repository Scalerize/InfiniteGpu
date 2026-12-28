using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Independent, closed-form reference points shared by calibration and the CPU tests.</summary>
internal static class SpecialProbe
{
    internal static TensorRegion Build(OperationKind kind, int side)
    {
        var call = new SpecialArithmetic(kind);
        var inputs = Enumerable.Range(0, call.Arity).Select(i =>
            new TensorSpec(kind is OperationKind.Gcd or OperationKind.Lcm ||
                kind == OperationKind.Ldexp && i == 1 ? ScalarType.Int64 : ScalarType.Float32, [side, side])).ToArray();
        return new(inputs, [new(call, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var kind = program.Steps[0].Operation.Kind;
        var inputs = new byte[program.InputCount][];
        for (int i = 0; i < inputs.Length; ++i)
        {
            var input = program.Values[i];
            var data = inputs[i] = new byte[input.Bytes];
            if (input.Type == ScalarType.Int64)
                MemoryMarshal.Cast<byte, long>(data).Fill(kind == OperationKind.Ldexp ? 0 : i == 0 ? 12 : 18);
            else
                MemoryMarshal.Cast<byte, float>(data).Fill((kind, i) switch
                {
                    (OperationKind.GammaGradient, 1) => .5f,
                    (OperationKind.DirichletGradient, 0) => .25f,
                    (OperationKind.DirichletGradient, 2) => 2,
                    (OperationKind.HurwitzZeta, 0) => 2,
                    (OperationKind.LogitGradient, 1) => .5f,
                    _ => 1
                });
        }
        double value = kind switch
        {
            OperationKind.Atan2 => MathF.PI / 4,
            OperationKind.CopySign => 1,
            OperationKind.SignBit => 0,
            OperationKind.NextAfter => 1,
            OperationKind.Ldexp => 1,
            OperationKind.IsClose => 1,
            OperationKind.Gcd => 6,
            OperationKind.Lcm => 36,
            OperationKind.Digamma => -.5772156649,
            OperationKind.PolyGamma => Math.PI * Math.PI / 6,
            OperationKind.LogGamma => 0,
            OperationKind.MvLogGamma => 0,
            OperationKind.GammaGradient => .806979116825318,
            OperationKind.DirichletGradient => Math.Log(4) / 3,
            OperationKind.GammaP => 1 - Math.Exp(-1),
            OperationKind.GammaQ => Math.Exp(-1),
            OperationKind.HurwitzZeta => Math.PI * Math.PI / 6,
            OperationKind.AiryAi => .13529241631288142,
            OperationKind.BesselJ0 => .7651976865579666,
            OperationKind.BesselJ1 => .4400505857449335,
            OperationKind.BesselY0 => .08825696421567696,
            OperationKind.BesselY1 => -.7812128213002887,
            OperationKind.SphericalBesselJ0 => Math.Sin(1),
            OperationKind.LogSigmoidGradient => .5,
            OperationKind.LogitGradient => 4,
            _ => throw new NotSupportedException()
        };
        var output = program.Values[^1];
        var expected = new byte[output.Bytes];
        switch (output.Type)
        {
            case ScalarType.Int64: MemoryMarshal.Cast<byte, long>(expected).Fill((long)value); break;
            case ScalarType.Bool: expected.AsSpan().Fill((byte)value); break;
            default: MemoryMarshal.Cast<byte, float>(expected).Fill((float)value); break;
        }
        return (inputs, expected);
    }
}
