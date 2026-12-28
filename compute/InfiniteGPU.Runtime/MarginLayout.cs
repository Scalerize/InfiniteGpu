using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal readonly struct MarginLayout
{
    internal const int MaximumClasses = 8192;
    internal const int Workspace = MaximumClasses / 8;
    internal int Rows { get; }
    internal int Classes { get; }
    internal int LabelWidth { get; }
    internal TensorSpec Output { get; }
    internal long Work { get; }

    internal MarginLayout(MarginObjective operation, TensorSpec[] inputs)
    {
        if (!operation.Accepts(inputs.Length)) throw Invalid();
        int slot = operation.Gradient ? 1 : 0;
        var sample = inputs[slot];
        var target = inputs[slot + 1];
        if (sample.Type != ScalarType.Float32 || sample.Dimensions.Length is < 1 or > 2 ||
            target.Type != ScalarType.Int64 || sample.Dimensions[^1] > MaximumClasses) throw Invalid();
        Classes = (int)sample.Dimensions[^1];
        Rows = sample.Dimensions.Length == 1 ? 1 : (int)sample.Dimensions[0];
        LabelWidth = operation.Multiple ? Classes : 1;
        if (operation.Multiple)
        {
            if (!sample.Dimensions.AsSpan().SequenceEqual(target.Dimensions.AsSpan()) ||
                operation.Gradient && !inputs[^1].Matches(sample)) throw Invalid();
        }
        else
        {
            if (target.Dimensions.Length > 1 || target.Bytes != (long)Rows * sizeof(long) ||
                operation.Weighted && (inputs[^1].Type != ScalarType.Float32 ||
                    inputs[^1].Dimensions is not [var length] || length != Classes)) throw Invalid();
        }
        bool perRow = operation.Reduction == LossReduction.None &&
            target.Dimensions.Length > (operation.Multiple ? 1 : 0);
        var loss = new TensorSpec(ScalarType.Float32, perRow ? [Rows] : []);
        if (operation.Gradient && !inputs[0].Matches(loss)) throw Invalid();
        Output = operation.Gradient || operation.Mask ? sample : loss;
        long cost = (long)Rows * Classes;
        Work = cost * (operation.Mask ? 4 : 6 + (operation.Gradient ? 12 : 9) * LabelWidth);
    }

    private static InvalidDataException Invalid() => new("Margin loss requires compatible class labels and cotangents.");
}
