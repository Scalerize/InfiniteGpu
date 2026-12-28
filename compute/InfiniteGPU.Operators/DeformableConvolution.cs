namespace InfiniteGPU.Compute.Operators;

/// <summary>A two-dimensional convolution with a bilinear sampling offset per tap.
/// Offset groups partition the input channels independently of convolution groups.</summary>
public sealed record DeformableConvolution : PortableOperation
{
    public Convolution Filter { get; }
    public int OffsetGroups { get; }
    public bool Modulated { get; }

    public DeformableConvolution(Convolution filter, int offsetGroups = 1, bool modulated = false)
        : base(OperationKind.DeformConv)
    {
        if (filter.Axes.Length != 2 || filter.Padding != PaddingMode.Explicit || offsetGroups < 1)
            throw new InvalidDataException("Expected 2D deformable convolution with explicit padding.");
        Filter = filter;
        OffsetGroups = offsetGroups;
        Modulated = modulated;
    }

    public override bool Accepts(int inputs) => inputs == 3 + (Filter.HasBias ? 1 : 0) + (Modulated ? 1 : 0);
}
