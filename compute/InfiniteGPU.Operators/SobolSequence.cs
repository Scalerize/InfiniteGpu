namespace InfiniteGPU.Compute.Operators;

public enum SobolStep { Initialize, Scramble, Points, Advance }

/// <summary>Base-two Sobol sequence. A call has no implicit engine or mutable
/// generator. The incoming point and direction table are ordinary operands.</summary>
public sealed record SobolSequence : PortableOperation
{
    public const int Precision = 30;
    public const int Scale = 1 << Precision;
    public SobolStep Step { get; }
    public int Dimension { get; }
    public int Count { get; }
    public int Generated { get; }

    public SobolSequence(SobolStep step, int dimension, int count = 0, int generated = 0)
        : base(OperationKind.SobolSequence)
    {
        if (!Enum.IsDefined(step) || dimension is < 1 or > 256 ||
            step == SobolStep.Initialize && dimension > 2 ||
            (step is SobolStep.Points or SobolStep.Advance ?
                count < 1 || generated < 0 || (long)generated + count >= Scale ||
                step == SobolStep.Points && count > 65536 : count != 0 || generated != 0))
            throw new InvalidDataException("Invalid Sobol dimensions or sequence range.");
        Step = step;
        Dimension = dimension;
        Count = count;
        Generated = generated;
    }

    public override bool Accepts(int inputs) => inputs == (Step == SobolStep.Initialize ? 1 : 2);
    public long Work => Step switch
    {
        SobolStep.Initialize => Dimension * Precision * 3L,
        SobolStep.Scramble => Dimension * Precision * Precision * 6L,
        SobolStep.Advance => Dimension * Precision * 2L,
        _ => Dimension * (4L * Count + Precision)
    };
}
