namespace InfiniteGPU.Compute.Operators;

/// <summary>Little-endian reinterpretation of a dense tensor. Neither shape nor storage size changes.</summary>
public sealed record TensorBitCast : PortableOperation
{
    public ScalarType Target { get; }

    public TensorBitCast(ScalarType target) : base(OperationKind.BitCast)
    {
        if (!Supports(target)) throw new ArgumentOutOfRangeException(nameof(target));
        Target = target;
    }

    public override bool Accepts(int inputs) => inputs == 1;

    public static bool Supports(ScalarType type) => type is ScalarType.Float32 or ScalarType.Int32 or
        ScalarType.Int8 or ScalarType.UInt8 or ScalarType.Bool or ScalarType.Int64 or ScalarType.Float64 or ScalarType.Complex64;

    // Integer bytes are not guaranteed to be canonical ONNX boolean values.
    public bool CanRead(ScalarType from) => Target switch
    {
        ScalarType.Bool => from == ScalarType.Bool,
        ScalarType.UInt8 or ScalarType.Int8 => from is ScalarType.UInt8 or ScalarType.Int8 or ScalarType.Bool,
        ScalarType.Int32 or ScalarType.Float32 => from is ScalarType.Int32 or ScalarType.Float32,
        _ => from is ScalarType.Int64 or ScalarType.Float64 or ScalarType.Complex64
    };
}
