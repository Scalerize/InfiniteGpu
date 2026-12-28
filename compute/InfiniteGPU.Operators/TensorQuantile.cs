namespace InfiniteGPU.Compute.Operators;

public enum QuantileInterpolation { Linear, Lower, Higher, Nearest, Midpoint }

/// <summary>Reduce one axis or a whole tensor at one or more probabilities.</summary>
public sealed record TensorQuantile : PortableOperation
{
    public long? Axis { get; }
    public bool KeepDimensions { get; }
    public bool IgnoreNaN { get; }
    public QuantileInterpolation Method { get; }

    public TensorQuantile(long? axis, bool keepDimensions, bool ignoreNaN, QuantileInterpolation method)
        : base(OperationKind.Quantile)
    {
        if (!Enum.IsDefined(method)) throw new InvalidDataException("Unknown quantile interpolation.");
        Axis = axis;
        KeepDimensions = keepDimensions;
        IgnoreNaN = ignoreNaN;
        Method = method;
    }

    public override bool Accepts(int inputs) => inputs == 2;
}
