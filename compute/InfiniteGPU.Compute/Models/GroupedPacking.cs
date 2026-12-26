using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>For group-wise integer projections the scale varies along the output dimension.
/// GPTQ packs along input rows, while AWQ GEMM packs eight permuted output channels.</summary>
public enum PackingOrder : byte
{
    RowAffine, Gptq, GptqV2, GptqIndex, GptqIndexV2, AwqGemm, NvFp4, MxFp4, MxFp8,
    Int8, Fp8, FineGrainedFp8
}

public readonly partial record struct GroupedPacking
{
    internal bool Indexed => Order is PackingOrder.GptqIndex or PackingOrder.GptqIndexV2;
    internal long ChannelGroups(long inputs) => Indexed && SourceGroups > 0 ? SourceGroups : (inputs - 1) / GroupSize + 1;
    internal bool IncrementZero => Order is PackingOrder.Gptq or PackingOrder.GptqIndex;
    public bool Channels => Order is >= PackingOrder.Gptq and <= PackingOrder.AwqGemm;

    internal bool Floating => Order is PackingOrder.NvFp4 or PackingOrder.MxFp4 or PackingOrder.MxFp8;

    // Decoder configuration uses a floating-point view for shape inference. The
    // side tensor itself remains an array of E8M0 or E4M3 bytes on disk.
    internal string LogicalType => Floating ? "BF16" : ScaleType;

    public string LogicalName(string name) => Channels ? QuantizedPrefix(name) + "weight" : name;

    internal static string QuantizedPrefix(string name) => name.EndsWith(".qweight", StringComparison.Ordinal)
        ? name[..^7] : throw new InvalidDataException(TensorProgram.Incomplete);

    private TensorShape ChannelsPhysical(TensorShape logical)
    {
        if (logical.Dimensions is not [> 0 and <= int.MaxValue, > 0 and <= int.MaxValue] ||
            GroupSize <= 0 || ScaleType is not ("F32" or "F16" or "BF16") ||
            !Enum.IsDefined(Order) || (Order == PackingOrder.AwqGemm ? Bits != 4 : Bits is not (2 or 3 or 4 or 8)))
            throw new InvalidDataException("Invalid group-wise projection descriptor.");

        long rows = logical.Dimensions[1], columns = logical.Dimensions[0];
        if (columns * Bits % 32 != 0 || Order != PackingOrder.AwqGemm && rows * Bits % 32 != 0)
            throw new InvalidDataException("Invalid integer projection alignment.");
        long[] shape = Order == PackingOrder.AwqGemm
            ? [rows, columns * Bits / 32] : [rows * Bits / 32, columns];
        return new(Prefix(logical.Name) + "qweight", shape) { StorageType = "I32", Packing = this };
    }

    internal (long Rows, long Columns) LogicalDimensions(TensorShape physical)
    {
        long rows = physical.Dimensions[^2], columns = physical.Dimensions[^1];
        if (Scaled) return (rows, columns);
        long packed = !Channels || Order == PackingOrder.AwqGemm ? columns : rows;
        if (checked(packed * 32) % Bits != 0) throw new InvalidDataException(TensorProgram.Incomplete);
        long expanded = checked(packed * 32) / Bits;
        return Order switch
        {
            _ when !Channels => (rows, expanded),
            PackingOrder.AwqGemm => (expanded, rows),
            _ => (columns, expanded)
        };
    }

    internal IEnumerable<TensorShape> Parameters(TensorShape matrix)
    {
        if (Scaled)
        {
            foreach (var t in ScaledParameters(matrix)) yield return t;
            yield break;
        }
        if (!Channels)
        {
            yield return Side(matrix, "scales");
            if (!Floating) yield return Side(matrix, "biases");
            yield break;
        }
        var (outputs, inputs) = LogicalDimensions(matrix);
        string prefix = QuantizedPrefix(matrix.Name);
        long groups = ChannelGroups(inputs);
        yield return new(prefix + "scales", [groups, outputs]) { StorageType = ScaleType, Auxiliary = true };
        yield return new(prefix + "qzeros", [groups, outputs * Bits / 32]) { StorageType = "I32", Auxiliary = true };
        if (Indexed) yield return new(prefix + "g_idx", [inputs]) { StorageType = "I32", Auxiliary = true };
    }

    internal static GroupedPacking ReadChannels(JsonElement settings, WeightSlice tensor,
        IReadOnlyDictionary<string, WeightSlice> source)
    {
        var prefix = QuantizedPrefix(tensor.Name);
        if (!source.TryGetValue(prefix + "scales", out var scales) || tensor.Dimensions is not [> 0, > 0] ||
            !settings.TryGetProperty("bits", out var precision) || precision.ValueKind != JsonValueKind.Number ||
            !precision.TryGetInt32(out int bits) || bits is not (2 or 3 or 4 or 8) ||
            !settings.TryGetProperty("group_size", out var size) || size.ValueKind != JsonValueKind.Number ||
            !size.TryGetInt32(out int groupSize) || groupSize < -1 || groupSize == 0)
            throw new InvalidDataException(TensorProgram.Incomplete);
        string? Value(string key)
        {
            if (!settings.TryGetProperty(key, out var item) || item.ValueKind == JsonValueKind.Null) return null;
            if (item.ValueKind != JsonValueKind.String) throw new InvalidDataException("Invalid quantization setting.");
            return item.GetString()!.ToLowerInvariant();
        }
        bool indexed = source.ContainsKey(prefix + "g_idx");
        bool needsIndex = settings.TryGetProperty("desc_act", out var act) && act.ValueKind == JsonValueKind.True;
        PackingOrder order = Value("quant_method") switch
        {
            "awq" when bits == 4 && !indexed && Value("version") is "gemm" or null &&
                Value("format") is "gemm" or null => PackingOrder.AwqGemm,
            "gptq" when indexed || !needsIndex || groupSize == -1 =>
                (Value("checkpoint_format") ?? Value("format")) switch
                {
                    "gptq" or null => indexed ? PackingOrder.GptqIndex : PackingOrder.Gptq,
                    "gptq_v2" => indexed ? PackingOrder.GptqIndexV2 : PackingOrder.GptqV2,
                    _ => throw new NotSupportedException("Unsupported GPTQ packing order.")
                },
            _ => throw new NotSupportedException("Unsupported integer packing or missing group indices.")
        };
        if (groupSize == -1) groupSize = checked((int)(order == PackingOrder.AwqGemm
            ? tensor.Dimensions[0] : tensor.Dimensions[0] * 32 / bits));
        return new(bits, groupSize, scales.DType, order);
    }
}
