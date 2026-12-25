namespace InfiniteGPU.Compute.Models;

/// <summary>Rows of a compressed matrix. A consumer chooses the number of decoded rows to hold at once.</summary>
public interface IMatrixRows : IDisposable
{
    int Rows { get; }
    int Columns { get; }
    bool Transposed => false;
    float? ActivationScale => null;
    ActivationQuantization? Activation => null;
    void ReadRows(int first, int count, Span<float> target, CancellationToken cancellation);
}

/// <summary>Fetch several noncontiguous rows as one operation. A remote-backed reader
/// can visit a fixed set of ranges without disclosing the requested row indices.</summary>
public interface IIndexedMatrixRows : IMatrixRows
{
    void Gather(ReadOnlySpan<int> indices, Span<float> target, CancellationToken cancellation);
}

/// <summary>Optional direct BF16 rows. The caller supplies the final 16-bit tile.</summary>
public interface IBFloat16Rows : IMatrixRows
{
    bool SupportsBFloat16 { get; }
    void ReadBFloat16Rows(int first, int count, Span<ushort> target, CancellationToken cancellation);
}

/// <summary>Optional direct matrix-vector product. Returning false leaves the standard row path available.</summary>
public interface IMatrixVector
{
    /// <summary>Maximum contiguous input rows processed during a single read of the matrix.</summary>
    int MaxBatch => 1;
    bool TryMultiply(ReadOnlySpan<float> input, Span<float> output, CancellationToken cancellation);
}

public enum BlockEncoding { NvFp4, MxFp8, Affine, MxFp4, Int8, Fp8 }

/// <summary>Logical dimensions and physical tensors of a block-scaled SafeTensors matrix.</summary>
public sealed partial record BlockMatrix
{
    public required WeightSlice Values { get; init; }
    public required WeightSlice Scales { get; init; }
    public WeightSlice? GlobalScale { get; init; }
    public WeightSlice? InputScale { get; init; }
    public required BlockEncoding Encoding { get; init; }
    public int Rows => checked((int)Values.Dimensions[0]);
    public int Columns => Packing is { Scaled: false } packed ? checked((int)(Values.Dimensions[1] * 32L / packed.Bits))
        : checked((int)Values.Dimensions[1] * (Encoding == BlockEncoding.NvFp4 ? 2 : 1));
    public int RowBytes => checked((int)(Values.Length / Rows));
    public int ScaleBytes => Packing is { Scaled: true } p
        ? checked((1 + (Columns - 1) / p.GroupSize) * (p.ScaleType == "F32" ? 4 : 2))
        : checked((int)(Scales.Length / Rows));
    public long Bytes => checked(Values.Length + Scales.Length + (Biases?.Length ?? 0L) + (GlobalScale?.Length ?? 0) + (InputScale?.Length ?? 0));

    private BlockMatrix() { }

    public static bool IsCompressed(WeightSlice tensor) =>
        tensor.Name.EndsWith(".weight", StringComparison.Ordinal) && tensor.DType is "U8" or "F8_E4M3";

    internal static string InputScaleName(string name) => name[..^"weight".Length] + "input_scale";

    public static BlockMatrix Bind(WeightSlice values, Func<string, WeightSlice?> lookup)
    {
        if (!IsCompressed(values) || values.Dimensions is not [> 0 and <= int.MaxValue, > 0 and <= int.MaxValue] ||
            checked(values.Dimensions[0] * values.Dimensions[1]) != values.Length)
            throw new NotSupportedException(TensorProgram.Incomplete);

        var encoding = values.DType == "U8" ? BlockEncoding.NvFp4 : BlockEncoding.MxFp8;
        bool packed = encoding == BlockEncoding.NvFp4;
        var scales = lookup(values.Name + (packed ? "_scale" : "_scale_inv"));
        var global = packed ? lookup(values.Name + "_scale_2") : null;
        var input = packed ? lookup(InputScaleName(values.Name)) : null;
        int groupBytes = packed ? 8 : 32;
        long rows = values.Dimensions[0], columns = values.Dimensions[1];
        if (columns % groupBytes != 0 || packed && columns > int.MaxValue / 2 ||
            scales is not { Dimensions: [var scaleRows, var scaleColumns] } ||
            scales.DType != (packed ? "F8_E4M3" : "U8") ||
            scaleRows != rows || scaleColumns != columns / groupBytes || scales.Length != values.Length / groupBytes ||
            packed && !Scalar(global) || input is not null && !Scalar(input))
            throw new NotSupportedException(TensorProgram.Incomplete);

        return new() { Values = values, Scales = scales, GlobalScale = global, InputScale = input, Encoding = encoding };
    }

    private static bool Scalar(WeightSlice? s) => s is { DType: "F32", Length: 4, Dimensions: [] or [1] };
}
