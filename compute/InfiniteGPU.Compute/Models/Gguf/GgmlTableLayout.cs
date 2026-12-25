namespace InfiniteGPU.Compute.Models;

/// <summary>One packed row stripe and its private activation and verification scratch.</summary>
internal readonly record struct GgmlTableLayout(GgmlType Type, int Rows, int Columns)
{
    internal static bool Wide => System.Runtime.Intrinsics.Vector512.IsHardwareAccelerated &&
        System.Runtime.Intrinsics.X86.Avx512F.IsSupported;
    internal static int Lanes => Wide ? 16 : 8;

    internal static bool Supports(GgmlType type) =>
        type is GgmlType.Q2_K or GgmlType.Q4_K or GgmlType.Q4_0 &&
        GgmlVector.Supports(type) && System.Runtime.Intrinsics.X86.Bmi2.X64.IsSupported;

    internal int Group => Type == GgmlType.Q2_K ? 16 : 32;
    internal int Pairs => Type == GgmlType.Q2_K ? 1 : 2;
    internal long IndexBytes => checked((long)Rows * (Columns / 4) * Pairs);
    internal long ScaleCount => (long)Rows * (Columns / Group);
    private long ScratchBytes => (long)Columns * Lanes + (long)(Columns / Group) * sizeof(float);
    private long RowBytes => (long)(Columns / 4) * Pairs + (long)(Columns / Group) * 2 * sizeof(float) + sizeof(float);
    internal long Bytes => checked(ScratchBytes + Rows * RowBytes);

    internal GgmlTableLayout Within(int limit)
    {
        long count = Math.Min(Rows, Math.Max(0, limit - ScratchBytes) / RowBytes);
        return this with { Rows = checked((int)(count / Lanes * Lanes)) };
    }
}
