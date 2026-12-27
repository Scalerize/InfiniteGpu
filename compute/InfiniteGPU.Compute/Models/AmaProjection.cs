namespace InfiniteGPU.Compute.Models;

/// <summary>Shape of a flat, lossless 16-bit stream from amafloat-torch.
/// Each slice interleaves 128 high-byte streams. Low bytes stay row-major.
/// The local SafeTensors views partition the original blob without repacking.</summary>
internal sealed record AmaLayout(int Rows, int Columns, int Slices, bool Half)
{
    internal const int Lanes = 128;
    internal const int ValuesPerGroup = Lanes * 8;
    internal const int LookupBytes = 512;
    internal const int GuardWords = 512;
    internal const string Index = "amaf_offsets";
    internal const string Stream = "amaf_words";
    internal const string Tail = "amaf_padding";
    internal const string BFloat = "amaf_bf16";
    internal const string Float16 = "amaf_f16";
    private string Table => Half ? Float16 : BFloat;
    internal long Count => checked((long)Rows * Columns);
    internal int Groups => checked((int)((Count + ValuesPerGroup - 1) / ValuesPerGroup));
    internal long Padded => (long)Groups * ValuesPerGroup;
    private long OffsetBytes => 4L * (Slices + 1);
    internal long Align => (-OffsetBytes & 255);
    internal long StreamOffset => LookupBytes + OffsetBytes + Align;

    internal static bool IsIndex(string name) => name.EndsWith("." + Index, StringComparison.Ordinal);

    internal static bool IsSide(string name) =>
        name.AsSpan()[(name.LastIndexOf('.') + 1)..] is Index or Stream or Tail or BFloat or Float16;

    internal void Validate(long blobBytes)
    {
        if (Rows < 1 || Columns is < 1 or > 65536 || Slices is < 1 or > 1 << 20 ||
            Count > (long)int.MaxValue * ValuesPerGroup || Slices > Groups || Groups > 1024L * Slices)
            throw Invalid();
        long bytes = checked(blobBytes - Padded - StreamOffset - GuardWords * sizeof(uint));
        if (bytes % (Lanes * sizeof(uint)) != 0 || bytes < 2L * Slices * Lanes * sizeof(uint) ||
            bytes > 2L * Groups * Lanes * sizeof(uint)) throw Invalid();
    }

    internal ProjectionRange[] Split(string name, long bytes)
    {
        Validate(bytes);
        string stem = name[..^"weight".Length];
        long words = LookupBytes + OffsetBytes;
        long low = bytes - Padded;
        List<ProjectionRange> segments =
        [
            new(stem + Table, 0, LookupBytes),
            new(stem + Index, LookupBytes, OffsetBytes, sizeof(uint)),
            new(stem + Stream, words, low - words),
            new(name, low, Count, Columns)
        ];
        if (Padded > Count) segments.Add(new(stem + Tail, low + Count, Padded - Count));
        return [.. segments];
    }

    internal static InvalidDataException Invalid() => new("Invalid lossless projection directory or bitstream.");
}

internal sealed record AmaProjection(AmaLayout Layout, WeightSlice Values, WeightSlice Lookup, WeightSlice Index,
    WeightSlice Words, WeightSlice? Padding)
{
    internal static AmaProjection Bind(WeightSlice weight, Func<string, WeightSlice?> get)
    {
        string stem = weight.Name[..^"weight".Length];
        var index = get(stem + AmaLayout.Index);
        var half = get(stem + AmaLayout.Float16);
        var wide = get(stem + AmaLayout.BFloat);
        var table = half ?? wide;
        var stream = get(stem + AmaLayout.Stream);
        var pad = get(stem + AmaLayout.Tail);
        if (weight.DType != "U8" || weight.Dimensions is not [> 0 and <= int.MaxValue, > 0 and <= 65536] ||
            index is not { DType: "U8", Dimensions: [>= 2 and <= (1 << 20) + 1, 4] } ||
            table is not { DType: "U8", Dimensions: [AmaLayout.LookupBytes], Length: AmaLayout.LookupBytes } ||
            half != null && wide != null || stream is not { DType: "U8", Dimensions: [> 0] } ||
            weight.File != table.File || weight.File != index.File || weight.File != stream.File ||
            stream.Length != stream.Dimensions[0] || index.Length != index.Dimensions[0] * sizeof(uint))
            throw AmaLayout.Invalid();
        var layout = new AmaLayout((int)weight.Dimensions[0], (int)weight.Dimensions[1],
            (int)index.Dimensions[0] - 1, half != null);
        layout.Validate(checked(weight.Length + index.Length + table.Length + stream.Length + (pad?.Length ?? 0)));
        if (layout.Count != weight.Length || (layout.Padded == layout.Count ? pad != null :
            pad is not { DType: "U8", Dimensions: [> 0] } || pad.File != weight.File ||
            pad.Dimensions[0] != layout.Padded - layout.Count || pad.Length != pad.Dimensions[0]))
            throw AmaLayout.Invalid();
        return new(layout, weight, table, index, stream, pad);
    }
}
