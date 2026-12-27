using System.Numerics;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Compute.Execution;

/// <summary>Combine partial values in rank order, with the same finite-value checks for
/// forward activations, backward gradients and shared parameter reductions.</summary>
public static class TensorReduction
{
    /// <summary>The destination is the already selected output interval. A shared
    /// interval accumulates contributions, a disjoint interval has exactly one source.</summary>
    public static void Merge(Exchange exchange, Span<float> destination, ReadOnlySpan<float> contribution)
    {
        if (exchange == Exchange.Sum)
        {
            Add(destination, contribution);
            return;
        }
        if (exchange != Exchange.Concatenate || destination.Length != contribution.Length)
            throw new InvalidDataException("Incompatible tensor interval.");
        foreach (float value in contribution)
            if (!float.IsFinite(value)) throw new ArithmeticException("Non-finite tensor contribution.");
        contribution.CopyTo(destination);
    }

    public static void Add(Span<float> sum, ReadOnlySpan<float> part)
    {
        if (sum.Length != part.Length) throw new InvalidDataException("Incompatible reduction shapes.");
        int i = 0;
        if (Vector.IsHardwareAccelerated)
            for (; i <= sum.Length - Vector<float>.Count; i += Vector<float>.Count)
            {
                var value = new Vector<float>(sum[i..]) + new Vector<float>(part[i..]);
                if (!Vector.AllWhereAllBitsSet(Vector.IsFinite(value))) throw InvalidSum();
                value.CopyTo(sum[i..]);
            }
        for (; i < sum.Length; ++i)
            if (!float.IsFinite(sum[i] += part[i])) throw InvalidSum();
        static ArithmeticException InvalidSum() => new("Non-finite tensor contribution.");
    }
}
