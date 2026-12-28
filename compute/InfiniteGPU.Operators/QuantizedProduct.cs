namespace InfiniteGPU.Compute.Operators;

/// <summary>8-bit convolution or matrix product, with raw Int32 accumulation or explicit requantization.</summary>
public sealed record QuantizedProduct : PortableOperation
{
    public Convolution? Window { get; }
    public bool Rescale => Kind is OperationKind.QLinearConv or OperationKind.QLinearMatMul;
    public bool LeftZero { get; }
    public bool RightZero { get; }
    public int Right => Rescale ? 3 : 1;
    public int LeftOffset => LeftZero ? 2 : -1;
    public int RightOffset => !RightZero ? -1 : Rescale ? 5 : LeftZero ? 3 : 2;

    public QuantizedProduct(OperationKind kind, Convolution? window = null, bool leftZero = true, bool rightZero = true)
        : base(kind)
    {
        if (kind is not (OperationKind.MatMulInteger or OperationKind.ConvInteger or
                OperationKind.QLinearConv or OperationKind.QLinearMatMul) ||
            (kind is OperationKind.ConvInteger or OperationKind.QLinearConv) != (window != null) ||
            kind == OperationKind.ConvInteger && window!.HasBias || Rescale && !(leftZero && rightZero))
            throw new ArgumentException("Incompatible quantized product parameters.");
        Window = window;
        LeftZero = leftZero;
        RightZero = rightZero;
    }

    public override bool Accepts(int inputs) => inputs == (Rescale
        ? Window?.HasBias == true ? 9 : 8
        : 2 + (LeftZero ? 1 : 0) + (RightZero ? 1 : 0));

    public long[] OutputShape(ReadOnlySpan<long> data, ReadOnlySpan<long> weights)
    {
        if (Window != null) return Window.OutputShape(data, weights);
        if (data.Length < 2 || weights.Length < 2)
            throw new NotSupportedException("Integer matrix products require explicit row and column dimensions.");
        return TensorDimensions.MatMul(data, weights) ?? throw new InvalidDataException("Mismatched integer product dimensions.");
    }
}
