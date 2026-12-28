namespace InfiniteGPU.Compute.Operators;

/// <summary>Temporal convolution with data [time,batch,channel], weights
/// [kernel,input,output], and a per-output-channel bias.</summary>
public sealed record TemporalConvolution : PortableOperation
{
    public Convolution Window { get; }

    public TemporalConvolution(long padding) : base(OperationKind.Conv)
    {
        if (padding is < 0 or > int.MaxValue) throw new InvalidDataException("Invalid temporal padding.");
        Window = new(1, 1, true, [1], [padding], [1]);
    }

    public override bool Accepts(int inputs) => inputs == 3;
}

/// <summary>One projection of a convolution adjoint, using the exact same
/// channel-first geometry and group partition as the forward operation.</summary>
public sealed record ConvolutionGradient : PortableOperation
{
    public Convolution Window { get; }
    public bool Temporal { get; }
    public int Projection { get; }

    public ConvolutionGradient(Convolution window, int projection, bool temporal = false)
        : base(OperationKind.ConvolutionGradient)
    {
        ArgumentNullException.ThrowIfNull(window);
        if ((uint)projection >= 3 || window.Padding != PaddingMode.Explicit || !window.HasBias ||
            window.Axes.Any(axis => axis.Before != axis.After || axis.Before > int.MaxValue ||
                axis.Stride > int.MaxValue || axis.Dilation > int.MaxValue) ||
            temporal && (window.Axes.Length != 1 || window.Groups != 1 || window.Axes[0] is not { Stride: 1, Dilation: 1 }))
            throw new InvalidDataException("Invalid convolution adjoint.");
        Window = window;
        Temporal = temporal;
        Projection = projection;
    }

    // Incoming gradient, input and filter. The time-major API additionally
    // provides the original bias, whose shape must match the forward result.
    public override bool Accepts(int inputs) => inputs == (Temporal ? 4 : 3);
}

/// <summary>One adjoint of a dense layer or a matrix product. Operands
/// are always the upstream gradient, the layer input and the weight.</summary>
public sealed record ProductGradient : PortableOperation
{
    public bool Linear { get; }
    public int Projection { get; }

    public ProductGradient(bool linear, int projection) : base(OperationKind.ProductGradient)
    {
        if ((uint)projection >= (linear ? 3 : 2)) throw new InvalidDataException("Invalid matrix derivative.");
        Linear = linear;
        Projection = projection;
    }

    public override bool Accepts(int inputs) => inputs == 3;
}
