namespace InfiniteGPU.Compute.Models;

public sealed partial record DecoderConfig
{
    internal DecoderConfig WithGroupedStorage(Dictionary<string, WeightSlice> logical,
        Dictionary<string, GroupedPacking> formats)
    {
        if (Storage?.IsGguf == true || Gated != null || Hybrid is { Compressed: true } || ProjectionStorage != null)
            throw new NotSupportedException(TensorProgram.Incomplete);
        var shape = Shape with { Storage = null };
        var tensors = WeightLayout.Enumerate(shape, new(0, shape.Layers), false).ToArray();
        var types = new byte[tensors.Length];
        var bits = new byte[tensors.Length];
        var groups = new int[tensors.Length];
        byte[]? orders = null;
        var profiles = new Dictionary<ByteScales, int>();
        int[]? profileIndexes = null;
        for (int i = 0; i < tensors.Length; i++)
        {
            var t = tensors[i];
            if (!logical.TryGetValue(t.Name, out var item)) throw new InvalidDataException(TensorProgram.Incomplete);
            item.Validate(t);
            types[i] = (byte)StorageType(item.DType);
            if (!formats.TryGetValue(t.Name, out var format)) continue;
            bits[i] = (byte)format.Bits;
            groups[i] = format.GroupSize;
            if (format.Order != PackingOrder.RowAffine) (orders ??= new byte[tensors.Length])[i] = (byte)format.Order;
            if (format.Scales is not { } profile) continue;
            if (!profiles.TryGetValue(profile, out int index)) profiles.Add(profile, index = profiles.Count);
            if (index != 0) (profileIndexes ??= new int[tensors.Length])[i] = index;
        }
        var table = new PackingTable(bits, groups)
        {
            Orders = orders, ProfileIndexes = profileIndexes,
            Profiles = profiles.Count == 0 ? null : profiles.OrderBy(p => p.Value).Select(p => p.Key).ToArray()
        };
        var storage = Hybrid == null ? new DecoderStorage(types, AdjacentRotary: false, IsGguf: false)
            { Packing = table } : null;
        if (Storage?.Packing != null && Storage != storage) throw new InvalidDataException(TensorProgram.Incomplete);
        var result = this with
        {
            Storage = storage,
            Hybrid = Hybrid is null ? null : Hybrid with { Packing = table },
            Dtype = types.All(t => t is (byte)GgmlType.Bf16 or (byte)GgmlType.I64) ? "bfloat16" :
                types.All(t => t is (byte)GgmlType.F16 or (byte)GgmlType.I64) ? "float16" : "float32"
        };
        result.Validate();
        return result;
    }

    private static GgmlType StorageType(string dtype) => dtype switch
    {
        "I64" => GgmlType.I64, "F32" => GgmlType.F32, "F16" => GgmlType.F16, "BF16" => GgmlType.Bf16,
        _ => throw new NotSupportedException(TensorProgram.Incomplete)
    };
}
