namespace InfiniteGPU.Compute.Operators;

/// <summary>Insertion before equal boundaries, or after them for a right-side lookup.</summary>
public sealed record SortedInsertion(bool Right = false) : PortableOperation(OperationKind.SearchSorted)
{
    public override bool Accepts(int inputs) => inputs == 2;
}
