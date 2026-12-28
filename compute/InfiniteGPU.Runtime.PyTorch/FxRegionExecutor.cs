using InfiniteGPU.Compute.Operators;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.Runtime.PyTorch;

/// <summary>Bind the actual call (including scalar literals) each time a compiled FX region runs.</summary>
public sealed class FxRegionExecutor(IRegionExecutor executor, ExecutionPolicy policy, long maxBytes, bool training = false) : IFxExecutor
{
    public IReadOnlyList<FxTensor> Execute(FxRegion region, IReadOnlyList<FxTensor> inputs, CancellationToken ct)
    {
        var binding = FxBinding.ForExecution(region, inputs, maxBytes, training, ct);
        var program = binding.Program;
        var result = executor.Execute(program, binding.Data, policy, ct);
        if (result.Tensors.Length != program.Outputs.Length) throw new InvalidDataException("Incorrect response arity.");
        if (program.HasVariableOutputs && (result.OutputDimensions.IsDefault ||
            result.OutputDimensions.Length != program.Outputs.Length))
            throw new InvalidDataException("Missing dynamic FX result dimensions.");
        var tensors = new Dictionary<int, FxTensor>(program.Outputs.Length);
        for (int i = 0; i < program.Outputs.Length; i++)
        {
            int id = program.Outputs[i];
            var layout = program.Values[id];
            var actual = program.HasVariableOutputs ? result.OutputDimensions[i] : layout.Dimensions;
            if (actual.IsDefault || result.Tensors[i] == null ||
                layout.CheckedBytes(layout.Type, actual.AsSpan()) != result.Tensors[i].Length)
                throw new InvalidDataException("Incorrect FX tensor extent.");
            var tensor = new FxTensor(FxTensor.ResultType(layout),
                actual.Select(n => checked((int)n)).ToArray(), result.Tensors[i]) { ChannelAxis = layout.ChannelAxis };
            tensors.Add(id, tensor);
        }
        var outputs = binding.Outputs.Select(index => tensors[index]).ToArray();
        binding.ValidateOutputs(outputs);
        return outputs;
    }
}
