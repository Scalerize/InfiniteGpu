using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;
using InfiniteGPU.Desktop.Services;

namespace InfiniteGPU.PartitionTests;

internal static class Graphs
{
    internal static readonly OnnxParsingService Parser = new();
    internal static readonly OnnxPartitionerService Partitioner = new(Parser, new OnnxSizeService());
    internal static readonly OnnxModelCompilerService Compiler = new(Parser, Partitioner);

    internal static ModelProto Model(string name = "test") => new()
    {
        IrVersion = 9,
        OpsetImport = { new OperatorSetIdProto { Version = 17 } },
        Graph = new GraphProto { Name = name }
    };

    internal static ValueInfoProto Tensor(string name, int type, params object[] dimensions)
    {
        var shape = new TensorShapeProto();
        foreach (var dimension in dimensions)
            shape.Dim.Add(dimension is string symbol
                ? new TensorShapeProto.Types.Dimension { DimParam = symbol }
                : new TensorShapeProto.Types.Dimension { DimValue = Convert.ToInt64(dimension) });
        return new ValueInfoProto
        {
            Name = name,
            Type = new TypeProto { TensorType = new TypeProto.Types.Tensor { ElemType = type, Shape = shape } }
        };
    }

    internal static NodeProto Op(string op, string[] inputs, params string[] outputs) =>
        new() { OpType = op, Input = { inputs }, Output = { outputs } };

    internal static NamedOnnxValue Input<T>(string name, T[] data, params int[] shape) =>
        NamedOnnxValue.CreateFromTensor(name, new DenseTensor<T>(data, shape));

    internal static ModelProto Chain(int count)
    {
        var m = Model("chain");
        m.Graph.Input.Add(Tensor("x0", 1, "batch", 64));
        for (int i = 1; i <= count; i++)
        {
            m.Graph.Node.Add(Op("Relu", [$"x{i-1}"], $"x{i}"));
            (i == count ? m.Graph.Output : m.Graph.ValueInfo).Add(Tensor($"x{i}", 1, "batch", 64));
        }
        return m;
    }
}
