using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed partial class BridgeParityTests
{
    private void VerifyAttention(string sample, byte[] model, NamedOnnxValue[] inputs)
    {
        const int ranks = 2;
        var plan = Graphs.Compiler.CompileSource(model, inputs, 1 << 28, null, ranks, default, 1,
            AttentionTests.Devices, null, tensorParallel: true).ToArray();
        // An export can contain several attention blocks. Locate the independently
        // evaluated heads by their common successor, excluding unrelated blocks.
        var stages = plan.Select(s => ModelProto.Parser.ParseFrom(s.ModelBytes).Graph).ToArray();
        var heads = plan.Where(s => s.OutputNames.Count == 1 && stages[s.Index].Node.LastOrDefault()?.OpType == "MatMul" &&
            stages[s.Index].Node.Count(n => n.OpType == "Softmax") == 1 &&
            stages[s.Index].Node.Count(n => n.OpType == "MatMul") >= 2).ToDictionary(s => s.Index);
        var owners = plan.Select(s => s.PredecessorIndices.Where(heads.ContainsKey).ToArray())
            .FirstOrDefault(group => group.Length == ranks);
        Assert.True(owners != null, $"{sample}, expected two Softmax products feeding a common successor. " +
            string.Join(" / ", stages.Select((stage, i) => $"s{i}({string.Join(',', plan[i].PredecessorIndices)}) " +
                $"softmax={stage.Node.Count(n => n.OpType == "Softmax")} products={stage.Node.Count(n => n.OpType == "MatMul")}")));
        Assert.All(owners, rank => Assert.DoesNotContain(plan[rank].PredecessorIndices, id => owners.Contains(id)));
        var projections = owners.SelectMany(index => stages[index].Node).Count(n => n.OpType == "MatMul") - 2 * ranks;
        Assert.True(projections >= ranks, $"{sample}, no sliced input projection in at least one rank.");
        log.WriteLine($"{sample}, {owners.Length} head ranks, {projections} local projections, stages={plan.Length}, " +
            $"peak={plan.Max(s => s.EstimatedMemoryBytes)}, exchange={plan.Sum(s => s.TransferBytes)}.");
        Inference.Compare(model, plan, inputs);
    }
}
