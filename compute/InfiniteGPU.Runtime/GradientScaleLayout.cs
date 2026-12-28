using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal readonly struct GradientScaleLayout
{
    internal TensorSpec Output { get; }
    internal long Workspace { get; }
    internal long Work { get; }

    internal GradientScaleLayout(GradientScale op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length) || inputs.Any(i => i.VariableAxis != null)) throw Invalid();
        if (op.Stage is GradientScaleStage.Adjust or GradientScaleStage.Counter)
        {
            if (inputs[0].Type != ScalarType.Float32 || inputs[0].Dimensions.Length > 1 || inputs[0].Bytes != 4 ||
                !inputs[0].Matches(inputs[2]) || inputs[1].Type != ScalarType.Int32 ||
                !inputs[1].Dimensions.AsSpan().SequenceEqual(inputs[0].Dimensions.AsSpan())) throw Invalid();
            Output = op.Stage == GradientScaleStage.Counter ? inputs[1] : inputs[0];
            Workspace = 128;
            Work = 18;
        }
        else
        {
            if (inputs[^1].Bytes != 4 || inputs[^1].Dimensions.Length > 1 ||
                inputs.Any(i => i.Type != ScalarType.Float32) ||
                inputs[0].Dimensions.Length < inputs[^1].Dimensions.Length && op.Stage == GradientScaleStage.Unscale)
                throw Invalid();
            Output = op.Stage == GradientScaleStage.Unscale ? inputs[0] : inputs[^1];
            long count = 0;
            for (int i = 0; i + 1 < inputs.Length; ++i) count += inputs[i].Bytes / 4;
            Workspace = op.Stage == GradientScaleStage.Unscale ? 0 : 11 * count + 32 * inputs.Length;
            Work = op.Stage == GradientScaleStage.Unscale ? count : 5 * count + 2 * inputs.Length;
        }

        static InvalidDataException Invalid() => new("Expected float gradients, a scalar float scale and an Int32 counter.");
    }
}
