using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.PythonBridge;

/// <summary>ScalarType in the pinned ATen ABI. ATen boxes the result of a type query as an
/// integer, while a model is also allowed to supply a pinned torch.dtype object as an argument.</summary>
internal static class TorchTypeIndex
{
    internal static ScalarType Decode(long number) => number switch
    {
        0 => ScalarType.UInt8,
        1 => ScalarType.Int8,
        2 => ScalarType.Int16,
        3 => ScalarType.Int32,
        4 => ScalarType.Int64,
        5 => ScalarType.Float16,
        6 => ScalarType.Float32,
        7 => ScalarType.Float64,
        9 => ScalarType.Complex64,
        10 => ScalarType.Complex128,
        11 => ScalarType.Bool,
        15 => ScalarType.BFloat16,
        _ => throw new NotSupportedException("Unsupported ATen dtype.")
    };

    internal static int Encode(ScalarType type) => type switch
    {
        ScalarType.UInt8 => 0,
        ScalarType.Int8 => 1,
        ScalarType.Int16 => 2,
        ScalarType.Int32 => 3,
        ScalarType.Int64 => 4,
        ScalarType.Float16 => 5,
        ScalarType.Float32 => 6,
        ScalarType.Float64 => 7,
        ScalarType.Complex64 => 9,
        ScalarType.Complex128 => 10,
        ScalarType.Bool => 11,
        ScalarType.BFloat16 => 15,
        _ => throw new NotSupportedException("Unsupported ATen dtype.")
    };
}
