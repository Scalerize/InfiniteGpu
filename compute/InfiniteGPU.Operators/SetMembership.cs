namespace InfiniteGPU.Compute.Operators;

/// <summary>Elementwise membership in a flattened set. Preserve integer token IDs
/// without reducing precision through a floating-point representation.</summary>
public sealed record SetMembership(bool Invert = false) : PortableOperation(OperationKind.IsIn)
{
    public override bool Accepts(int inputs) => inputs == 2;

    public (long Workspace, long Work) Cost(int values, int candidates, int width, int rank)
    {
        long pairs = (long)values * candidates;
        if (values <= 0 || candidates <= 0 || width is not (4 or 8) || rank is < 0 or > 32 ||
            pairs > int.MaxValue / sizeof(float))
            throw new InvalidDataException("Membership comparison matrix exceeds tensor bounds.");
        // Flattened operands, equality matrix, FP32 zero/one matrix and its
        // reduction, boolean projection, optional inversion and shape tensors.
        long workspace = ((long)values + candidates) * width + 5 * pairs +
            (Invert ? 6L : 5L) * values + (4L + rank) * sizeof(long);
        return (workspace, 3 * pairs + (Invert ? 2L : 1L) * values);
    }
}
