using System.Numerics;

namespace InfiniteGPU.Runtime;

/// <summary>FP32 SGD on a private staging buffer. Discard the buffer on cancellation or a non-finite result.</summary>
public static class SgdKernel
{
    private const int Block = 4096;

    public static bool TryApply(Span<float> weights, ReadOnlySpan<float> gradients, float rate,
        CancellationToken cancellation) => Apply(weights, gradients, rate, cancellation, vectorize: weights.Length >= Vector<float>.Count);

    internal static bool Apply(Span<float> weights, ReadOnlySpan<float> gradients, float rate,
        CancellationToken cancellation, bool vectorize)
    {
        cancellation.ThrowIfCancellationRequested();
        if (weights.IsEmpty || weights.Length != gradients.Length || weights.Overlaps(gradients) ||
            !float.IsFinite(rate) || rate <= 0)
            throw new InvalidDataException("Invalid SGD operands.");

        int offset = 0;
        while (offset < weights.Length)
        {
            cancellation.ThrowIfCancellationRequested();
            int end = offset + Math.Min(Block, weights.Length - offset);
            if (vectorize && Vector.IsHardwareAccelerated)
            {
                var scale = new Vector<float>(rate);
                var finite = new Vector<float>(float.MaxValue);
                for (; offset <= end - Vector<float>.Count; offset += Vector<float>.Count)
                {
                    var current = new Vector<float>(weights[offset..]);
                    var gradient = new Vector<float>(gradients[offset..]);
                    // Keep the multiplication and subtraction distinct to match the scalar checkpoint.
                    var next = current - scale * gradient;
                    if (!Vector.LessThanOrEqualAll(Vector.Abs(next), finite)) return false;
                    next.CopyTo(weights[offset..]);
                }
            }

            for (; offset < end; offset++)
            {
                float next = weights[offset] - rate * gradients[offset];
                if (!float.IsFinite(next)) return false;
                weights[offset] = next;
            }
        }
        cancellation.ThrowIfCancellationRequested();
        return true;
    }
}
