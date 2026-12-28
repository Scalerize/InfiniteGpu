namespace InfiniteGPU.Compute.Operators;

/// <summary>Pure affine quantization simulation with tensor parameters or scalar settings.
/// A backward operation denotes an explicit gradient formula, never an optimizer update.</summary>
public sealed record AffineSimulation : PortableOperation
{
    public int? Axis { get; }
    public int Minimum { get; }
    public int Maximum { get; }
    public int Projection { get; }
    public bool Learnable { get; }
    public bool Backward { get; }
    public bool EnabledInput { get; }
    public float GradFactor { get; }
    public float? Scale { get; }
    public int ZeroPoint { get; }

    public AffineSimulation(int? axis, int minimum, int maximum, int projection, bool learnable, bool backward,
        bool enabledInput, float gradFactor, float? scale, int zeroPoint)
        : base(backward ? OperationKind.FakeQuantizeGradient : OperationKind.FakeQuantize)
    {
        if (axis is < 0 or >= 32 || minimum < short.MinValue || maximum > ushort.MaxValue || minimum > maximum ||
            projection < 0 || projection > (backward ? 2 : learnable ? 0 : 1) ||
            backward && (!learnable || minimum > 0 || maximum < 0) || !float.IsFinite(gradFactor) ||
            enabledInput && (learnable || axis != null) || scale == null && zeroPoint != 0 ||
            scale != null && (axis != null || learnable || enabledInput))
            throw new InvalidDataException("Invalid quantization settings.");
        if (scale is float value) _ = new FakeQuantization(value, zeroPoint, minimum, maximum);
        Axis = axis;
        Minimum = minimum;
        Maximum = maximum;
        Projection = projection;
        Learnable = learnable;
        Backward = backward;
        EnabledInput = enabledInput;
        GradFactor = gradFactor;
        Scale = scale;
        ZeroPoint = zeroPoint;
    }

    public override bool Accepts(int inputs) => inputs == (Scale.HasValue ? 1 : Backward || EnabledInput ? 4 : 3);
}
