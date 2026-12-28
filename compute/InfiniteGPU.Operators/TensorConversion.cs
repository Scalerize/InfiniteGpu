namespace InfiniteGPU.Compute.Operators;

/// <summary>Convert values without changing dimensions. A second tensor can supply the type alone.</summary>
public sealed record TensorConversion : PortableOperation
{
    public ScalarType? Target { get; }

    public TensorConversion(ScalarType? target = null)
        : base(target.HasValue ? OperationKind.Cast : OperationKind.CastLike)
    {
        if (target is not (null or ScalarType.Bool or ScalarType.Int64 or ScalarType.Float32))
            throw new ArgumentOutOfRangeException(nameof(target));
        Target = target;
    }

    public override bool Accepts(int inputs) => inputs == (Target.HasValue ? 1 : 2);
}
