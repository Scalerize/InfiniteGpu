using Microsoft.ML.OnnxRuntime;
using Onnx;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

internal sealed record SharedInputFixture(ModelProto Model, NamedOnnxValue[] Inputs)
{
    internal static SharedInputFixture Create(int rows = 4)
    {
        var model = Graphs.Model("shared-inputs");
        var graph = model.Graph;
        graph.Input.Add(Tensor("gain", 1));
        graph.Input.Add(Tensor("bias", 1, 4));
        graph.Input.Add(Tensor("w", 1, 4, 4));
        graph.Input.Add(Tensor("x", 1, "batch", 4));
        graph.Input.Add(Tensor("skip", 1, "batch", 4));
        graph.Input.Add(Tensor("context", 1, 1, 4));
        graph.Output.Add(Tensor("y", 1, "batch", 4));
        graph.Initializer.Add(new TensorProto
        {
            Name = "p", DataType = 1, Dims = { 4, 4 },
            FloatData = { 1, 0, 0, 1, 0, 1, 1, 0, 1, 0, 1, 0, 0, 1, 0, 1 }
        });
        graph.Node.Add(Op("MatMul", ["x", "w"], "product"));
        graph.Node.Add(Op("Add", ["product", "bias"], "offset"));
        graph.Node.Add(Op("MatMul", ["offset", "p"], "projected"));
        graph.Node.Add(Op("Mul", ["projected", "gain"], "scale"));
        graph.Node.Add(Op("Add", ["scale", "skip"], "joined"));
        graph.Node.Add(Op("Add", ["joined", "context"], "y"));
        float[] Data(int count, int seed) => Enumerable.Range(seed, count).Select(i => (i % 31 - 13) / 8f).ToArray();
        return new(model,
        [
            Input("gain", new[] { 1.5f }),
            Input("bias", Data(4, 9), 4),
            Input("w", Data(16, 2), 4, 4),
            Input("x", Data(rows * 4, 21), rows, 4),
            Input("skip", Data(rows * 4, 17), rows, 4),
            Input("context", Data(4, 4), 1, 4)
        ]);
    }
}
