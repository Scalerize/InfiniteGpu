using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public readonly record struct RecurrentAdjointLayout
{
    // One static graph iteration per frame. Never expand an unbounded recurrence.
    public const int MaximumFrames = 32;
    public RecurrentGeometry Geometry { get; }
    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long Work { get; }
    public long Products { get; }

    public RecurrentAdjointLayout(RecurrentAdjoint op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length) || inputs[1].Dimensions is not [1,_,var hidden] ||
            hidden > int.MaxValue/8 || inputs.Any(x => x.VariableAxis != null)) throw Invalid();
        var layer = new RecurrentLayer(OperationKind.LSTM,(int)hidden,new(true,false,true,true,false),
            layout: RecurrentLayout.Stacked);
        var forward = new RecurrentExecution(layer,inputs[..7]);
        Geometry = forward.Geometry;
        if (Geometry.Frames > MaximumFrames || !inputs[7].Matches(forward.Output) ||
            !inputs[8].Matches(inputs[1]) || !inputs[9].Matches(inputs[2])) throw Invalid();
        Output = inputs[op.Projection];
        checked
        {
            long rows = Geometry.Frames*Geometry.Batch;
            long gateValues = rows*hidden;
            // Each gate has three products with both matrices (forward, input
            // gradient, parameter gradient). Two scalar operations per product.
            Products = 24 * gateValues * (Geometry.Features + hidden);
            Work = Products + 108 * gateValues;
            // Conservative sum of gate histories, per-step intermediates and
            // reduction buffers, including flattened views and both transposes.
            Workspace = sizeof(float) * (168*gateValues + 4*rows*Geometry.Features +
                16*hidden*(Geometry.Features+hidden) + 32*hidden) + 1024L*Geometry.Frames;
        }
    }

    private static InvalidDataException Invalid() => new("Invalid single-layer LSTM adjoint shapes.");
}

public sealed partial class TensorRegion
{
    public bool SharesRecurrentAdjoint(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is RecurrentAdjoint current && Steps[step-1].Operation is RecurrentAdjoint previous &&
        previous.Projection < current.Projection &&
        Steps[step].Inputs.AsSpan().SequenceEqual(Steps[step-1].Inputs.AsSpan());
}
