namespace InfiniteGPU.Compute.Models;

public static class RecurrentCheckpoints
{
    /// <summary>Bound stored recurrent states and the live segment replayed for backpropagation.</summary>
    public static (int Segment, int States) Layout(int tokens, int recurrent)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tokens);
        ArgumentOutOfRangeException.ThrowIfNegative(recurrent);
        if (recurrent == 0) return default;
        int stride = (int)Math.Ceiling(Math.Sqrt((long)tokens * recurrent));
        // min(T, 2 ceil(sqrt(T*R))) is monotone in tokens and layer count, as required
        // by the placement searches. A single segment needs no checkpoint at all.
        return 2L * stride >= tokens ? (tokens, tokens) : (stride, 2 * stride);
    }
}
