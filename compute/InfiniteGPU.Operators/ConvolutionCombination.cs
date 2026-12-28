namespace InfiniteGPU.Compute.Operators;

/// <summary>Convolution with a residual and activation, or a sum of the two convolution
/// contributions in the directional derivative of a convolution's output.</summary>
public sealed record ConvolutionCombination : PortableOperation
{
    public Convolution Window { get; }
    public bool SecondOrder { get; }
    public float? ResidualScale { get; }

    public ConvolutionCombination(Convolution window, bool secondOrder, float? residualScale)
        : base(OperationKind.CombinedConvolution)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!window.KernelShape.IsEmpty || window.Padding != PaddingMode.Explicit ||
            secondOrder && (!window.HasBias || residualScale.HasValue) ||
            residualScale is float scale && !float.IsFinite(scale))
            throw new InvalidDataException("Invalid combined convolution.");
        (Window, SecondOrder, ResidualScale) = (window, secondOrder, residualScale);
    }

    public override bool Accepts(int inputs) =>
        inputs == (SecondOrder ? 5 : 2 + (Window.HasBias ? 1 : 0) + (ResidualScale.HasValue ? 1 : 0));
}
