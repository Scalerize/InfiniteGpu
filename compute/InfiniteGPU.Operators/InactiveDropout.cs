namespace InfiniteGPU.Compute.Operators;

/// <summary>Evaluation-only dropout with one data output. The original source
/// contract retains all potential effects. No training mask or generator is consumed.</summary>
public sealed record InactiveDropout : PortableOperation
{
    public double Probability { get; }

    public InactiveDropout(double probability) : base(OperationKind.InactiveDropout)
    {
        if (!double.IsFinite(probability) || probability is < 0 or > 1)
            throw new InvalidDataException("A dropout probability must be between zero and one.");
        Probability = probability;
    }

    public override bool Accepts(int inputs) => inputs == 1;
}
