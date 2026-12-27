using System.Runtime.InteropServices;
using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

internal sealed record CollectiveFixture(string Name, byte[] Model, NamedOnnxValue[] Inputs, long Limit)
{
    internal static CollectiveFixture Create(bool reduction)
    {
        string name = reduction ? "reduce-scatter" : "all-to-all";
        var model = Graphs.Model(name);
        var graph = model.Graph;
        int rows = reduction ? 32 : 128;
        int k = reduction ? 512 : 384;
        int n = reduction ? 128 : 32;
        int output = reduction ? 400 : 288;
        int[] dimensions = reduction ? [n] : [rows, k];
        var random = new Random(3031);
        float[] Values(int size) => Enumerable.Range(0, size).Select(_ => random.Next(-3, 4) / 16f).ToArray();
        void Weight(string key, int height, int width) => graph.Initializer.Add(new TensorProto
        {
            Name = key, DataType = 1, Dims = { height, width },
            RawData = ByteString.CopyFrom(MemoryMarshal.AsBytes(Values(height * width).AsSpan()))
        });

        graph.Input.Add(Tensor("x", 1, dimensions.Cast<object>().ToArray()));
        graph.Output.Add(Tensor("y", 1, reduction ? rows : n, output));
        if (reduction) Weight("a", rows, k);
        Weight("b", k, n);
        Weight("c", reduction ? n : rows, output);
        graph.Node.Add(Op("Gemm", reduction ? ["a", "b", "x"] : ["x", "b"], "hidden"));
        var second = Op("Gemm", ["hidden", "c"], "y");
        if (!reduction) second.Attribute.Add(new AttributeProto { Type = AttributeProto.Types.AttributeType.Int, Name = "transA", I = 1 });
        graph.Node.Add(second);
        var values = Values(dimensions.Aggregate((a, b) => a * b));
        return new(name, model.ToByteArray(), [Input("x", values, dimensions)], (reduction ? 360L : 286L) << 10);
    }
}
