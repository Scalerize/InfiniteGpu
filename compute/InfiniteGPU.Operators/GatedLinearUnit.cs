namespace InfiniteGPU.Compute.Operators;

/// <summary>FP32 gated linear unit. The reverse projection uses a saved input.
/// The directional derivative additionally consumes the saved output and an input tangent.</summary>
public sealed record GatedLinearUnit : PortableOperation
{
    public long Axis { get; }
    public int SampleIndex => Kind == OperationKind.Glu ? 0 : Kind == OperationKind.GluGradientTangent ? 2 : 1;

    public GatedLinearUnit(OperationKind kind, long axis) : base(kind)
    {
        if (kind is not (OperationKind.Glu or OperationKind.GluGradient or OperationKind.GluTangent or
            OperationKind.GluGradientTangent))
            throw new InvalidDataException("Unknown gated operation.");
        Axis = axis;
    }

    public override bool Accepts(int inputs) => Kind switch
    {
        OperationKind.Glu => inputs == 1,
        OperationKind.GluGradient => inputs == 2,
        OperationKind.GluGradientTangent => inputs == 5,
        _ => inputs == 3
    };

    // Include both halves even if a projection needs only one of them.
    public long Workspace(int sampleBytes) => IntermediateElements(sampleBytes) * sizeof(float) + (Kind switch
    {
        OperationKind.Glu => 4 * sizeof(long),
        OperationKind.GluGradient => sizeof(float),
        _ => 0
    });

    public long IntermediateElements(int sampleBytes) => sampleBytes / (2L * sizeof(float)) * (Kind switch
    {
        OperationKind.Glu => 3,
        OperationKind.GluGradient => 8,
        OperationKind.GluGradientTangent => 21,
        _ => 9
    });
}
