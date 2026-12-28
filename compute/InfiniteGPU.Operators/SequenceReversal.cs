namespace InfiniteGPU.Compute.Operators;

/// <summary>Reverse the valid prefix of each sequence, leaving its padding unchanged.</summary>
public sealed record SequenceReversal(bool BatchFirst = false) : PortableOperation(OperationKind.ReverseSequence)
{
    public int BatchAxis => BatchFirst ? 0 : 1;
    public int TimeAxis => 1 - BatchAxis;
    public override bool Accepts(int inputs) => inputs == 2;
}
