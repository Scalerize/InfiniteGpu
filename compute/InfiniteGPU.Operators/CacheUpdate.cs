namespace InfiniteGPU.Compute.Operators;

/// <summary>Write a contiguous sequence per batch row, optionally wrapping a circular cache.</summary>
public sealed record CacheUpdate : PortableOperation
{
    public int Axis { get; }
    public bool Positioned { get; }
    public bool Circular { get; }

    public CacheUpdate(int axis, bool positioned, bool circular = false) : base(OperationKind.TensorScatter)
    {
        if (axis is < 1 or >= 32) throw new ArgumentOutOfRangeException(nameof(axis));
        Axis = axis;
        Positioned = positioned;
        Circular = circular;
    }

    public override bool Accepts(int inputs) => inputs == (Positioned ? 3 : 2);
}
