namespace InfiniteGPU.Compute.Models;

public enum GgmlType : uint
{
    F32 = 0, F16 = 1, Q4_0 = 2, Q4_1 = 3, Q5_0 = 6, Q5_1 = 7, Q8_0 = 8, Q8_1 = 9,
    Q2_K = 10, Q3_K = 11, Q4_K = 12, Q5_K = 13, Q6_K = 14, Q8_K = 15,
    IQ2_XXS = 16, IQ2_XS = 17, IQ3_XXS = 18, IQ1_S = 19,
    IQ4_NL = 20, IQ3_S = 21, IQ2_S = 22, IQ4_XS = 23,
    I8 = 24, I16 = 25, I32 = 26, I64 = 27, F64 = 28, IQ1_M = 29, Bf16 = 30,
    TQ1_0 = 34, TQ2_0 = 35, MxFp4 = 39, NvFp4 = 40, Q1_0 = 41, Q2_0 = 42, F8_E4M3 = 43, PTQ1_0 = 143
}

public readonly record struct GgmlBlock(int Elements, int Bytes)
{
    public static GgmlBlock For(GgmlType type) => type switch
    {
        GgmlType.F32 or GgmlType.I32 => new(1, 4),
        GgmlType.F16 or GgmlType.Bf16 or GgmlType.I16 => new(1, 2),
        GgmlType.I8 or GgmlType.F8_E4M3 => new(1, 1),
        GgmlType.F64 or GgmlType.I64 => new(1, 8),
        GgmlType.Q4_0 => new(32, 18), GgmlType.Q4_1 => new(32, 20),
        GgmlType.Q5_0 => new(32, 22), GgmlType.Q5_1 => new(32, 24),
        GgmlType.Q8_0 => new(32, 34), GgmlType.Q8_1 => new(32, 36),
        GgmlType.Q2_K => new(256, 84), GgmlType.Q3_K => new(256, 110),
        GgmlType.Q4_K => new(256, 144), GgmlType.Q5_K => new(256, 176),
        GgmlType.Q6_K => new(256, 210), GgmlType.Q8_K => new(256, 292),
        GgmlType.IQ1_S => new(256, 50), GgmlType.IQ1_M => new(256, 56),
        GgmlType.IQ2_XXS => new(256, 66), GgmlType.IQ2_XS => new(256, 74),
        GgmlType.IQ2_S => new(256, 82), GgmlType.IQ3_XXS => new(256, 98), GgmlType.IQ3_S => new(256, 110),
        GgmlType.IQ4_NL => new(32, 18), GgmlType.IQ4_XS => new(256, 136),
        GgmlType.TQ1_0 => new(256, 54), GgmlType.TQ2_0 => new(256, 66), GgmlType.PTQ1_0 => new(128, 28),
        GgmlType.Q1_0 => new(128, 18), GgmlType.Q2_0 => new(64, 18),
        GgmlType.MxFp4 => new(32, 17), GgmlType.NvFp4 => new(64, 36),
        _ => throw new NotSupportedException($"Unsupported GGUF tensor encoding {(uint)type}.")
    };

    internal static bool IsQuantized(GgmlType type) => type == GgmlType.F8_E4M3 || For(type).Elements > 1;

    public long RowBytes(long columns) => columns > 0 && columns % Elements == 0
        ? checked(columns / Elements * Bytes) : throw GgufHeader.Invalid();
}

public sealed record GgufTensor(string Name, long Offset, long Length, GgmlType Type, long[] Dimensions)
{
    internal string? Volume { get; init; }
}

public sealed partial class GgufHeader
{
    // At least one name byte and one dimension, plus the fixed type, length, rank and offset fields.
    private const int MinimumTensor = 8 + 1 + 4 + 8 + 4 + 8;

    internal static async Task<(GgufTensor[] Tensors, long DataOffset)> DirectoryAsync(GgufReader reader,
        int count, int alignment, long fileBytes, CancellationToken ct)
    {
        if (count < 1 || (long)count * MinimumTensor > reader.Left || alignment < 1 ||
            (alignment & (alignment - 1)) != 0) throw Invalid();
        reader.Alignment = alignment;
        var tensors = new GgufTensor[count];
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < count; ++i)
        {
            ct.ThrowIfCancellationRequested();
            long floor = (count - i - 1L) * MinimumTensor;
            reader.Guaranteed = floor + 24; // rank, first dimension, type and offset
            string name = await reader.TextAsync();
            reader.Guaranteed = floor + 12;
            int rank = await reader.CountAsync(4, 8);
            // Dense Conv3d filters have five axes (output, input, time, height, width).
            if (rank is < 1 or > 5 || name.Length == 0 || name.Any(char.IsControl) || !names.Add(name))
                throw Invalid();
            var dimensions = new long[rank];
            long rows = 1;
            for (int j = rank - 1; j >= 0; --j)
            {
                reader.Guaranteed = floor + 12 + 8L * j;
                long n = checked((long)await reader.IntegerAsync(8));
                if (n < 1) throw Invalid();
                dimensions[j] = n;
                if (j != rank - 1) rows = checked(rows * n);
            }
            reader.Guaranteed = floor + 8;
            var type = (GgmlType)await reader.IntegerAsync(4);
            if (rank == 5 && type is not (GgmlType.F32 or GgmlType.F16 or GgmlType.Bf16)) throw Invalid();
            var length = checked(rows * GgmlBlock.For(type).RowBytes(dimensions[^1]));
            reader.Guaranteed = floor;
            long offset = checked((long)await reader.IntegerAsync(8));
            if (offset % alignment != 0) throw Invalid();
            tensors[i] = new(name, offset, length, type, dimensions);
        }
        long data = checked((reader.Position + alignment - 1) & -(long)alignment);
        Array.Sort(tensors, static (x, y) => x.Offset.CompareTo(y.Offset));
        long end = data;
        for (int i = 0; i < count; i++)
        {
            var tensor = tensors[i];
            long at = checked(data + tensor.Offset);
            if (at < end || at > fileBytes - tensor.Length) throw Invalid();
            end = at + tensor.Length;
            tensors[i] = tensor with { Offset = at };
        }
        return (tensors, data);
    }
}
