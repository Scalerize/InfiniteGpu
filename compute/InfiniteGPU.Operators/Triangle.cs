namespace InfiniteGPU.Compute.Operators;

/// <summary>Extracts a triangle on the final two axes of each matrix in a batch.</summary>
public sealed record Triangle(bool Upper, long Diagonal = 0) : PortableOperation(OperationKind.Trilu)
{
    public override bool Accepts(int inputs) => inputs == 1;

    public long EffectiveOffset(ReadOnlySpan<long> shape)
    {
        if (shape.Length < 2 || shape[^2] <= 0 || shape[^1] <= 0)
            throw new InvalidDataException("A triangle requires nonempty matrix axes.");
        // All diagonals outside the matrix produce a full matrix or all zeros.
        // Clamping avoids overflows when a kernel adds a row index to the offset.
        return Math.Clamp(Diagonal, -shape[^2], shape[^1]);
    }
}
