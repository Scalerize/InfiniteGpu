namespace InfiniteGPU.Compute.Operators;

/// <summary>A deterministic, addressable sequence. Offset counts individual words, not blocks.
/// The input supplies shape and dtype only. Retrying a region does not advance any mutable state.</summary>
public sealed record CounterRandom(long Seed, long Offset) : PortableOperation(OperationKind.CounterRandom)
{
    public override bool Accepts(int inputs) => inputs == 1;
}
