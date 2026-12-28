namespace InfiniteGPU.Compute.Operators;

public enum AffineFunction
{
    Quantize, QuantizeWithInputs, FromStorage, Dequantize, Storage, MaxPool, BatchNorm, Dynamic,
    ChannelQuantize, ChannelFromStorage, ChannelScales, ChannelZeroPoints, WeightQuantize, RowOffsets
}

/// <summary>Quantized 8-bit storage with per-tensor or per-channel parameters. The raw integer
/// type differs from a quantized tensor even when both hold identical storage bytes.</summary>
public sealed record QuantizedTensorOperation : PortableOperation
{
    public AffineFunction Function { get; }
    public bool Signed { get; }
    public double Scale { get; }
    public int ZeroPoint { get; }
    public double Epsilon { get; }
    public Pooling? Windows { get; }
    public int? ChannelAxis { get; }
    public int? ParameterIndex { get; }
    public int ParameterCount { get; }

    public QuantizedTensorOperation(AffineFunction function, bool signed, double scale = 1, int zeroPoint = 0,
        double epsilon = 0, Pooling? windows = null, int? channelAxis = null, int? parameterIndex = null,
        int parameterCount = 0) : base(function switch
        {
            AffineFunction.Quantize or AffineFunction.QuantizeWithInputs or AffineFunction.FromStorage or AffineFunction.Dynamic or
                AffineFunction.ChannelQuantize or AffineFunction.ChannelFromStorage or AffineFunction.WeightQuantize =>
                OperationKind.QuantizeLinear,
            AffineFunction.Dequantize or AffineFunction.Storage or AffineFunction.ChannelScales or
                AffineFunction.ChannelZeroPoints or AffineFunction.RowOffsets => OperationKind.DequantizeLinear,
            AffineFunction.MaxPool => OperationKind.MaxPool,
            AffineFunction.BatchNorm => OperationKind.BatchNormalization,
            _ => throw Invalid()
        })
    {
        if (function is AffineFunction.WeightQuantize or AffineFunction.RowOffsets && !signed ||
            function is not (AffineFunction.Quantize or AffineFunction.FromStorage or AffineFunction.BatchNorm) &&
                (scale != 1 || zeroPoint != 0) ||
            !float.IsNormal((float)scale) || scale <= 0 || !float.IsNormal(1f / (float)scale) ||
            zeroPoint < (signed ? sbyte.MinValue : byte.MinValue) ||
            zeroPoint > (signed ? sbyte.MaxValue : byte.MaxValue) ||
            !float.IsFinite((float)epsilon) || epsilon < 0 ||
            function != AffineFunction.BatchNorm && epsilon != 0 ||
            parameterCount is < 0 or > 62 || parameterIndex.HasValue != (parameterCount != 0) ||
            parameterIndex is int index && (function != AffineFunction.QuantizeWithInputs || (uint)index >= parameterCount) ||
            channelAxis is < 0 or >= 8 ||
            (function is AffineFunction.ChannelQuantize or AffineFunction.ChannelFromStorage) != channelAxis.HasValue ||
            (function == AffineFunction.MaxPool) != (windows != null) ||
            windows != null && (windows.Kind != OperationKind.MaxPool ||
                windows.Axes.Any(axis => axis.Before != axis.After || axis.Before > axis.Kernel / 2)))
            throw Invalid();
        Function = function;
        Signed = signed;
        Scale = scale;
        ZeroPoint = zeroPoint;
        Epsilon = epsilon;
        Windows = windows;
        ChannelAxis = channelAxis;
        ParameterIndex = parameterIndex;
        ParameterCount = parameterCount;
    }

    public override bool Accepts(int inputs) => inputs == Function switch
    {
        AffineFunction.QuantizeWithInputs or AffineFunction.ChannelQuantize or AffineFunction.ChannelFromStorage => 3,
        AffineFunction.BatchNorm => 5,
        _ => 1
    };

    private static InvalidDataException Invalid() => new("Invalid quantized tensor descriptor.");
}
