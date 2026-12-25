namespace InfiniteGPU.Compute.Models;

/// <summary>Fixed GGML vector codebooks. Entries are stored as bytes in lane order, independently of
/// host byte order. The resource packs the unsigned tables and then the signed IQ1 table, with no gaps.
/// Source and terms are in LICENSE-GGML.txt and ggml/src/ggml-common.h at
/// https://github.com/ggml-org/llama.cpp/commit/237d04487aef89b40e1b564bda5843308ac71b48.</summary>
internal static class ImportanceGrids
{
    private static readonly byte[] Data = Load();

    internal static ReadOnlySpan<byte> TwoXxs => Data.AsSpan(0, 256 * 8);
    internal static ReadOnlySpan<byte> TwoXs => Data.AsSpan(2048, 512 * 8);
    internal static ReadOnlySpan<byte> TwoS => Data.AsSpan(6144, 1024 * 8);
    internal static ReadOnlySpan<byte> ThreeXxs => Data.AsSpan(14336, 256 * 4);
    internal static ReadOnlySpan<byte> ThreeS => Data.AsSpan(15360, 512 * 4);
    internal static ReadOnlySpan<byte> One => Data.AsSpan(17408, 2048 * 8);

    private static byte[] Load()
    {
        using var resource = typeof(ImportanceGrids).Assembly.GetManifestResourceStream("InfiniteGPU.Compute.GgmlGrids");
        if (resource?.Length != 33792) throw GgufHeader.Invalid();
        byte[] buffer = GC.AllocateUninitializedArray<byte>((int)resource.Length);
        resource.ReadExactly(buffer);
        return buffer;
    }
}
