using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal readonly struct CombinedConvolutionLayout
{
    internal TensorSpec Output { get; }
    internal long Workspace { get; }
    internal long Work { get; }

    internal CombinedConvolutionLayout(ConvolutionCombination op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length) || inputs.Any(i => i.Type != ScalarType.Float32 || i.VariableAxis.HasValue))
            throw Invalid();
        Output = RegionShapes.Infer(op.Window, inputs[..(op.Window.HasBias ? 3 : 2)]);
        long cost = RegionWork.EstimateDense(op.Window, inputs[0], inputs[1], Output);
        long elements = Output.Bytes / 4;
        if (op.SecondOrder)
        {
            if (!inputs[0].Matches(inputs[3]) || !inputs[1].Matches(inputs[4])) throw Invalid();
            Workspace = 2L * Output.Bytes;
            Work = checked(cost * 2); // One bias add becomes the sum of the two products.
        }
        else
        {
            if (op.ResidualScale != null && !Output.Matches(inputs[^1])) throw Invalid();
            Workspace = op.ResidualScale != null ? Output.Bytes * 3L + 4 : Output.Bytes;
            Work = checked(cost + (op.ResidualScale != null ? 3 : 1) * elements);
        }
        static InvalidDataException Invalid() => new("Mismatched convolution projection shapes.");
    }
}
