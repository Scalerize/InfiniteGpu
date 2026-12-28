using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace InfiniteGPU.Runtime;

public sealed partial class TensorRegion
{
    private readonly int[] _halfWeights;

    // Native packing saturates values beyond the finite binary16 range and
    // can write to a contiguous source. Only accept the no-saturation subset.
    // IEEE ordered comparison rejects both signs of infinity and every NaN.
    internal static void CheckHalfWeights(ReadOnlySpan<byte> data,CancellationToken token)
    {
        const float maximum = 65504;
        token.ThrowIfCancellationRequested();
        var values = MemoryMarshal.Cast<byte,float>(data);
        int i = 0;
        if (Vector512.IsHardwareAccelerated && values.Length >= Vector512<float>.Count)
        {
            ref float start = ref MemoryMarshal.GetReference(values);
            var ceiling = Vector512.Create(maximum);
            for (; i <= values.Length - Vector512<float>.Count; i += Vector512<float>.Count)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var lanes = Vector512.LoadUnsafe(ref start,(nuint)i);
                if (!Vector512.LessThanOrEqualAll(Vector512.Abs(lanes),ceiling)) throw InvalidWeight();
            }
        }
        if (Vector.IsHardwareAccelerated && values.Length - i >= Vector<float>.Count)
        {
            var ceiling = new Vector<float>(maximum);
            for (; i <= values.Length - Vector<float>.Count; i += Vector<float>.Count)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var lanes = new Vector<float>(values[i..]);
                if (!Vector.LessThanOrEqualAll(Vector.Abs(lanes),ceiling)) throw InvalidWeight();
            }
        }
        for (; i < values.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (!(MathF.Abs(values[i]) <= maximum)) throw InvalidWeight();
        }
        static InvalidDataException InvalidWeight() =>
            new("Recurrent FP16 packing requires finite weights without saturation.");
    }
}
