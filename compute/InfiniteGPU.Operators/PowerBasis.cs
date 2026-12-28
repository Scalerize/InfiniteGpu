namespace InfiniteGPU.Compute.Operators;

/// <summary>Append a static sequence of ascending or descending powers, including x⁰.</summary>
public sealed record PowerBasis : PortableOperation
{
    public int Columns { get; }
    public bool Ascending { get; }

    public PowerBasis(long columns, bool ascending) : base(OperationKind.Vandermonde)
    {
        // Each added column requires one distinct factor in the portable graph.
        if (columns is < 2 or > 64) throw new InvalidDataException("Unsupported Vandermonde width.");
        Columns = (int)columns;
        Ascending = ascending;
    }

    public override bool Accepts(int inputs) => inputs == 1;
}
