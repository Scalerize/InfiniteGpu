using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Two-channel rows with unit standard deviation after adding epsilon.
/// The attention bias supplies a known residual, and the feed-forward layer
/// selects one of the analytically known activations at positive or negative one.</summary>
internal static class EncoderProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        int length = Math.Min(32, side);
        var op = new TransformerEncoder(2, 2, kind.UseGelu, kind.NormFirst, .75f);
        return new([Fp(1, length, 2), Fp(6, 2), Fp(6), Fp(2, 2), Fp(2),
                Fp(2), Fp(2), Fp(2), Fp(2), Fp(3, 2), Fp(3), Fp(2, 3), Fp(2)],
            [new(op, [.. Enumerable.Range(0, 13)])], [13], 1 << 20);

        static TensorSpec Fp(params long[] shape) => new(ScalarType.Float32, shape);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var op = (TransformerEncoder)program.Steps[0].Operation;
        var x = new float[program.Values[0].Bytes / sizeof(float)];
        var y = new float[x.Length];
        for (int i = 0; i < x.Length; i += 2)
        {
            bool positive = ((i / 2 + seed) & 1) == 1;
            double first = x[i] = positive ? .5f : -.5f;
            x[i + 1] = -x[i];
            double hidden = op.UseGelu ? positive ? .841344746068543 : -.158655253931457 : positive ? 1 : 0;
            if (op.NormFirst)
            {
                y[i] = (float)(first + .5 + hidden);
                y[i + 1] = (float)(-first + .5);
            }
            else
            {
                double offset = first + hidden / 2;
                y[i] = (float)(offset / Math.Sqrt(offset * offset + .75));
                y[i + 1] = -y[i];
            }
        }
        return ([Bytes(x), Bytes(1, 0, 0, 1, 1, 0, 0, 1, 0, 0, 0, 0), Bytes(0, 0, 0, 0, .5f, -.5f),
            Bytes(1, 0, 0, -1), Bytes(0, 0), Bytes(1, 1), Bytes(0, 0), Bytes(1, 1), Bytes(0, 0),
            Bytes(2, 0, 0, 1, 1, 0), Bytes(0, 0, 0), Bytes(1, 0, 0, 0, 0, 0), Bytes(0, 0)], Bytes(y));

        static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    }
}
