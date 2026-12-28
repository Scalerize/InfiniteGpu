using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal readonly struct BatchStageLayout
{
    internal TensorSpec Output { get; }
    internal long Workspace { get; }
    internal long Work { get; }

    internal BatchStageLayout(BatchStage op, TensorSpec[] inputs)
    {
        var x = inputs[0];
        if (!op.Accepts(inputs.Length) || x.Type != ScalarType.Float32 ||
            x.Dimensions.Length < 2) throw Invalid();
        long channels = x.Dimensions[1];
        var vector = new TensorSpec(ScalarType.Float32, [channels]);
        Output = op.Ports == 1 ? x : vector;
        long cost;
        switch (op.Function)
        {
            case BatchFunction.Gather:
            case BatchFunction.GatherWeighted:
                if (inputs[1].Type != ScalarType.Float32 || inputs[1].Dimensions is not [var shards, var width] ||
                    width != channels || !inputs[1].Matches(inputs[2]) || shards > 4096 ||
                    shards * op.Count > 16777216 || op.Function == BatchFunction.GatherWeighted &&
                        (inputs[3].Type != ScalarType.Float32 ||
                        inputs[3].Dimensions is not [var counts] || counts != shards)) throw Invalid();
                cost = 12L * inputs[1].Bytes + 6L * vector.Bytes;
                break;
            case BatchFunction.Variance:
            case BatchFunction.Statistics:
                if (x.Bytes / sizeof(float) <= channels) throw Invalid();
                cost = 2L * x.Bytes + 7L * vector.Bytes;
                break;
            case BatchFunction.Apply:
                if (inputs.Skip(1).Any(t => !t.Matches(vector))) throw Invalid();
                cost = 3L * x.Bytes + 4L * vector.Bytes;
                break;
            case BatchFunction.ReduceGradient:
                if (!x.Matches(inputs[1]) || inputs.Skip(2).Any(t => !t.Matches(vector))) throw Invalid();
                cost = 2L * x.Bytes + 5L * vector.Bytes;
                break;
            case BatchFunction.ApplyGradient:
                if (!x.Matches(inputs[1]) || inputs.Skip(2).Take(5).Any(t => !t.Matches(vector)) ||
                    inputs[7].Type != ScalarType.Int32 || inputs[7].Dimensions is not [var workers] || workers > 4096)
                    throw Invalid();
                cost = 4L * x.Bytes + 12L * vector.Bytes + inputs[7].Bytes;
                break;
            default: throw Invalid();
        }
        Workspace = checked(cost + 384);
        Work = cost / sizeof(float);
    }

    private static InvalidDataException Invalid() => new("Invalid channel, reduction or shard dimensions.");
}
