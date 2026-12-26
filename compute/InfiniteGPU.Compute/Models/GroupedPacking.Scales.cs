namespace InfiniteGPU.Compute.Models;

public readonly partial record struct GroupedPacking
{
    public ByteScales? Scales { get; init; }
    // Act-order indices still address the original scale table after cutting
    // an input interval. This local value is derived from the verified shape.
    internal int SourceGroups { get; init; }
    internal bool Scaled => Order is PackingOrder.Int8 or PackingOrder.Fp8 or PackingOrder.FineGrainedFp8;
    private bool Fine => Order == PackingOrder.FineGrainedFp8;

    internal string WeightScaleName(string weight) => weight + (Fine ? "_scale_inv" : "_scale");
    internal string InputScaleName(string weight) => Prefix(weight) + (Fine ? "activation_scale" : "input_scale");

    internal TensorShape ScaledMatrix(TensorShape logical)
    {
        if (Scales == null || Bits != 8 || GroupSize <= 0 || !ByteScales.IsReal(ScaleType) ||
            logical.Dimensions.Length is not (2 or 3) || logical.Dimensions.Any(n => n <= 0 || n > int.MaxValue) ||
            (Scales.Layout != ScaleLayout.Grid && (logical.Dimensions.Length == 3 || GroupSize != logical.Dimensions[^1])) ||
            (logical.Dimensions.Length == 3 && Scales.Input?.ScaleType != null))
            throw new InvalidDataException("Incompatible quantized matrix dimensions.");
        Scales.Validate();
        return new(logical.Name, logical.Dimensions)
        {
            StorageType = Order == PackingOrder.Int8 ? "I8" : "F8_E4M3", Packing = this
        };
    }

    private IEnumerable<TensorShape> ScaledParameters(TensorShape matrix)
    {
        var grid = Scales ?? throw new InvalidDataException(TensorProgram.Incomplete);
        long[] shape;
        if (grid.Layout == ScaleLayout.Grid)
        {
            shape = (long[])matrix.Dimensions.Clone();
            shape[^2] = 1 + (shape[^2] - 1) / grid.Rows;
            shape[^1] = 1 + (shape[^1] - 1) / GroupSize;
        }
        else shape = grid.Layout == ScaleLayout.Vector ? [1] : [];
        yield return new(WeightScaleName(matrix.Name), shape) { StorageType = ScaleType, Auxiliary = true };
        if (grid.Input is { ScaleType: { } type } input)
            yield return new(InputScaleName(matrix.Name), input.Vector ? [1] : []) { StorageType = type, Auxiliary = true };
    }
}
