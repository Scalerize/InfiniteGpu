namespace InfiniteGPU.Compute.Models;

public sealed partial record DecoderConfig
{
    /// <summary>Bind the actual storage types, independent of any declared preferred compute precision.
    /// Uniform dense models keep their compact constant-cost representation.</summary>
    internal DecoderConfig BindWeights(IReadOnlyCollection<WeightSlice> tensors) =>
        BindWeights(tensors.ToDictionary(t => t.Name, StringComparer.Ordinal));

    private DecoderConfig BindWeights(Dictionary<string, WeightSlice> tensors)
    {
        string? first = null;
        bool mixed = false;
        var shape = Shape;
        var layers = new Planning.LayerRange(0, NumHiddenLayers);
        foreach (var logical in WeightLayout.ForStage(shape, layers, false))
        {
            if (!tensors.TryGetValue(logical.Name, out var item)) throw new NotSupportedException(TensorProgram.Incomplete);
            item.Validate(logical);
            // Hash coefficients are integer metadata, independent of the model's floating-point precision.
            if (logical.StorageType == "I64") continue;
            first ??= item.DType;
            mixed |= first != item.DType;
        }
        var format = Storage;
        if (format == null && Hybrid == null && Gated == null && (mixed || Delta != null || Latent != null || Experts != null || CrossAttention != null || StateSpace != null))
        {
            var codes = WeightLayout.Enumerate(shape, layers, false)
                .Select(t => (byte)StorageType(tensors[t.Name].DType)).ToArray();
            format = new(codes, AdjacentRotary: false, IsGguf: false);
        }
        var result = this with
        {
            Storage = format,
            Dtype = mixed ? "float32" : first switch { "BF16" => "bfloat16", "F16" => "float16", _ => "float32" }
        };
        result.Validate();
        return result;
    }
}
