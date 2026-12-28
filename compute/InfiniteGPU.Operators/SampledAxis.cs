namespace InfiniteGPU.Compute.Operators;

/// <summary>FP32 samples between two runtime scalar endpoints, optionally exponentiated.
/// Endpoints are approached from opposite ends to retain precision at each boundary.</summary>
public sealed record SampledAxis : PortableOperation
{
    public int Steps { get; }
    public float Base { get; }

    public SampledAxis(OperationKind kind, long steps, float @base = 1) : base(kind)
    {
        if (kind is not (OperationKind.LinearSpace or OperationKind.LogSpace) || steps is < 1 or > 16_777_216 ||
            !float.IsFinite(@base) || @base <= 0 || kind == OperationKind.LinearSpace && @base != 1)
            throw new InvalidDataException("A sampled axis requires a bounded count and a finite positive base.");
        Steps = (int)steps;
        Base = @base;
    }

    public override bool Accepts(int inputs) => inputs == 2;

    // indices, reversed indices, two products, two shifted endpoints, selector,
    // the optional pre-power result and the scalar constants and temporaries.
    public long Workspace => Steps == 1 ? 2 * sizeof(long) :
        8 * sizeof(float) + (long)Steps * (1 + sizeof(float) * 7);
}
