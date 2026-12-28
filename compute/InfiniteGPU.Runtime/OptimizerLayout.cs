using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal readonly struct OptimizerLayout
{
    internal TensorSpec Output { get; }
    internal long Workspace { get; }
    internal long Work { get; }

    internal OptimizerLayout(OptimizerProjection op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length) || inputs[0].Dimensions.IsEmpty ||
            inputs.Any(t => t.Type != ScalarType.Float32 || t.VariableAxis != null)) throw Invalid();
        int parameterTensors = op.Family == OptimizerFamily.Sgd ? op.Parameters : op.Parameters - 1;
        for (int i = 1; i < inputs.Length; ++i)
        {
            if (i < parameterTensors ? !inputs[0].Matches(inputs[i]) : inputs[i].Bytes != sizeof(float) ||
                inputs[i].Dimensions.Length > 1) throw Invalid();
        }
        Output = inputs[op.Projection];
        long vectors = op.Family switch
        {
            OptimizerFamily.Sgd => 10,
            OptimizerFamily.Adagrad => 11,
            _ => 22
        };
        // One graph per tensor, including the moment updates, decay terms,
        // bias corrections and temporary parameter. Live results are separate.
        Workspace = vectors * inputs[0].Bytes + 512;
        Work = vectors * (inputs[0].Bytes / sizeof(float)) + 36;
        static InvalidDataException Invalid() => new("Expected dense FP32 optimizer state and scalar rate/counter.");
    }
}
