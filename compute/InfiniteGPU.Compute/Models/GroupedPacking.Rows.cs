using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>Grouped rows or channels of integer or floating-point weights. Each row uses
/// whole 32-bit words. Its scale, offset and optional channel order are stored separately.</summary>
public readonly partial record struct GroupedPacking(int Bits, int GroupSize, string ScaleType,
    PackingOrder Order = PackingOrder.RowAffine)
{
    internal static string Prefix(string weight) => weight.EndsWith(".weight", StringComparison.Ordinal)
        ? weight[..^6] : throw new InvalidDataException(TensorProgram.Incomplete);

    internal static GroupedPacking Bind(TensorShape logical, WeightSlice values,
        IReadOnlyDictionary<string, WeightSlice> tensors)
    {
        if (logical.Dimensions.Length is not (2 or 3) ||
            values.Dimensions.Length != logical.Dimensions.Length || values.DType != "U32")
            throw new InvalidDataException(TensorProgram.Incomplete);
        var key = Prefix(logical.Name);
        if (!tensors.TryGetValue(key + "scales", out var scales) || !tensors.TryGetValue(key + "biases", out var biases) ||
            scales.Dimensions.Length != logical.Dimensions.Length || scales.Dimensions[^1] <= 0 ||
            scales.DType is not ("F32" or "F16" or "BF16"))
            throw new InvalidDataException("A packed affine matrix needs matching scales and biases.");
        long columns = logical.Dimensions[^1];
        if (columns <= 0) throw new InvalidDataException(TensorProgram.Incomplete);
        var packing = new GroupedPacking(checked((int)(values.Dimensions[^1] * 32L / columns)),
            checked((int)(columns / scales.Dimensions[^1])), scales.DType);
        var matrix = packing.Physical(logical);
        values.Validate(matrix);
        scales.Validate(packing.Side(matrix, "scales"));
        biases.Validate(packing.Side(matrix, "biases"));
        return packing;
    }

    internal TensorShape Physical(TensorShape logical)
    {
        if (Scaled) return ScaledMatrix(logical);
        if (Scales != null) throw new InvalidDataException("Unexpected byte quantization metadata.");
        if (Channels) return ChannelsPhysical(logical);
        var dims = (long[])logical.Dimensions.Clone();
        if (dims.Length is not (2 or 3) || dims[^1] < 1 || Bits is < 1 or > 8 || GroupSize <= 0 ||
            dims[^1] % GroupSize != 0 || checked(dims[^1] * Bits) % 32 != 0 || !ValidRows())
            throw new InvalidDataException("Invalid packed storage dimensions.");
        dims[^1] = checked(dims[^1] * Bits / 32);
        return new(logical.Name, dims) { StorageType = "U32", Packing = this };
    }

    private bool ValidRows() => Order switch
    {
        PackingOrder.RowAffine => ScaleType is "F32" or "F16" or "BF16",
        PackingOrder.NvFp4 => Bits == 4 && GroupSize == 16 && ScaleType == "U8",
        PackingOrder.MxFp4 => Bits == 4 && GroupSize == 32 && ScaleType == "U8",
        PackingOrder.MxFp8 => Bits == 8 && GroupSize == 32 && ScaleType == "U8",
        _ => false
    };

    internal TensorShape Side(TensorShape matrix, string suffix)
    {
        var dims = (long[])matrix.Dimensions.Clone();
        dims[^1] = checked(dims[^1] * 32 / Bits / GroupSize);
        return new(Prefix(matrix.Name) + suffix, dims) { StorageType = ScaleType, Auxiliary = true };
    }

    internal static (TensorShape Logical, GroupedPacking Format) ReadRows(JsonElement description, WeightSlice values,
        IReadOnlyDictionary<string, WeightSlice> tensors)
    {
        if (values.Dimensions.Length is not (2 or 3) || values.Dimensions.Any(d => d < 1 || d > int.MaxValue))
            throw new InvalidDataException(TensorProgram.Incomplete);
        string key = Prefix(values.Name);
        if (!description.TryGetProperty("quantization", out var config) &&
            !description.TryGetProperty("quantization_config", out config) || config.ValueKind != JsonValueKind.Object)
            throw new NotSupportedException("Packed weights require a quantization description.");
        var local = config.TryGetProperty(values.PackingModule ?? key[..^1], out var module) ? module : config;
        if (local.ValueKind != JsonValueKind.Object ||
            !local.TryGetProperty("bits", out var precision) || precision.ValueKind != JsonValueKind.Number || !precision.TryGetInt32(out int bits) || bits is < 1 or > 8)
            throw new NotSupportedException("Unsupported or missing quantization settings.");
        string? kind = !local.TryGetProperty("mode", out var mode) ? "affine" :
            mode.ValueKind == JsonValueKind.String ? mode.GetString() : null;
        var shape = (long[])values.Dimensions.Clone();
        long rowBits = checked(32L * shape[^1]);
        if (rowBits % bits != 0 || (shape[^1] = rowBits / bits) > int.MaxValue) throw new InvalidDataException(TensorProgram.Incomplete);
        var logical = new TensorShape(values.Name, shape);
        GroupedPacking packing = kind switch
        {
            "affine" => Bind(logical, values, tensors),
            "nvfp4" when bits == 4 => new(4, 16, "U8", PackingOrder.NvFp4),
            "mxfp4" when bits == 4 => new(4, 32, "U8", PackingOrder.MxFp4),
            "mxfp8" when bits == 8 => new(8, 32, "U8", PackingOrder.MxFp8),
            _ => throw new NotSupportedException("Unsupported group quantization format or bit width.")
        };
        if (packing.Floating)
        {
            if (!tensors.TryGetValue(key + "scales", out var scales) || tensors.ContainsKey(key + "biases") ||
                tensors.ContainsKey(key + "global_scale") || tensors.ContainsKey(key + "weight_global_scale"))
                throw new NotSupportedException("Expected one floating-point scale per group and no other coefficients.");
            var physical = packing.Physical(logical);
            values.Validate(physical);
            scales.Validate(packing.Side(physical, "scales"));
        }
        if (local.TryGetProperty("group_size", out var size) && (size.ValueKind != JsonValueKind.Number || !size.TryGetInt32(out int group) || group != packing.GroupSize))
            throw new InvalidDataException("Group size disagrees with tensor dimensions.");
        return (logical with { StorageType = packing.LogicalType }, packing);
    }
}

/// <summary>Indexed in the same logical order as DecoderStorage. Zero denotes a dense tensor.</summary>
public sealed record PackingTable(byte[] Bits, int[] Groups)
{
    public byte[]? Orders { get; init; }
    // Most checkpoints share a single calibration scheme across every layer.
    // Store per-projection indices only when there is more than one scheme.
    public ByteScales[]? Profiles { get; init; }
    public int[]? ProfileIndexes { get; init; }
    internal bool Fits(int count) =>
        Bits?.Length == count && Groups?.Length == count && (Orders == null || Orders.Length == count) &&
        (Profiles == null ? ProfileIndexes == null :
            Profiles.Length is > 0 && Profiles.Length <= count && Profiles.All(p => p != null) &&
            (Profiles.Length == 1 ? ProfileIndexes == null : ProfileIndexes?.Length == count));

    internal GroupedPacking? At(int i, string? type)
    {
        if (Bits[i] == 0 && Groups[i] == 0 && Orders?[i] is null or 0) return null;
        var order = (PackingOrder)(Orders?[i] ?? 0);
        string? scale = order is PackingOrder.MxFp4 or PackingOrder.MxFp8 or PackingOrder.NvFp4 ? "U8" : type;
        var format = new GroupedPacking(Bits[i], Groups[i], scale ?? throw new InvalidDataException(TensorProgram.Incomplete), order);
        if (format.Scaled)
        {
            int index = ProfileIndexes?[i] ?? 0;
            if (Profiles == null || (uint)index >= (uint)Profiles.Length || Profiles[index] is not { } profile)
                throw new InvalidDataException("Missing matrix quantization profile.");
            format = format with { Scales = profile };
        }
        if (format.LogicalType != type) throw new InvalidDataException(TensorProgram.Incomplete);
        return format;
    }

    public bool Equals(PackingTable? other) => other != null && Orders.AsSpan().SequenceEqual(other.Orders) &&
        Profiles.AsSpan().SequenceEqual(other.Profiles) && ProfileIndexes.AsSpan().SequenceEqual(other.ProfileIndexes) &&
        Bits.AsSpan().SequenceEqual(other.Bits) &&
        Groups.AsSpan().SequenceEqual(other.Groups);

    public override int GetHashCode() => HashCode.Combine(Bits.Length, Groups.Length);
}
