using System.Runtime.InteropServices;
using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

internal sealed record FourBitFixture(ModelProto Model, NamedOnnxValue[] Inputs)
{
    internal static FourBitFixture Create(int k = 80, int channels = 11, int block = 16,
        bool flat = true, bool bias = true, int zeros = 2)
    {
        const int rows = 5, length = 2;
        var model = Graphs.Model("packed-columns");
        model.OpsetImport.Add(new OperatorSetIdProto { Domain = "com.microsoft", Version = 1 });
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, "batch", length, k));
        graph.Output.Add(Tensor("y", 1, "batch", length, channels));
        int groups = (k + block - 1) / block;
        int even = (groups + 1) / 2;
        long[] Table(int width) => flat ? [channels * width] : [channels, width];
        string Add<T>(string name, int type, long[] dimensions, T[] data) where T : unmanaged
        {
            graph.Initializer.Add(new TensorProto
            {
                Name = name, DataType = type, Dims = { dimensions },
                RawData = ByteString.CopyFrom(MemoryMarshal.AsBytes(data.AsSpan()))
            });
            return name;
        }

        string packed = Add("packed", 2, [channels, groups, block / 2],
            Enumerable.Range(0, channels * groups * block / 2).Select(i => (byte)(13 * i + i / 37)).ToArray());
        string scales = Add("scales", 1, Table(groups),
            Enumerable.Range(0, channels * groups).Select(i => (1 + i % 4) / 512f).ToArray());
        var node = Op("MatMulNBits", ["x", packed, scales], "y");
        if (zeros != 0 || bias)
            node.Input.Add(zeros switch
            {
                2 => Add("zeros", 2, Table(even),
                    Enumerable.Range(0, channels * even).Select(i => (byte)(0x77 + i % 4)).ToArray()),
                1 => Add("zeros", 1, Table(groups),
                    Enumerable.Range(0, channels * groups).Select(i => 7f + i % 3).ToArray()),
                0 => "",
                _ => throw new ArgumentOutOfRangeException(nameof(zeros))
            });
        if (bias)
        {
            node.Input.Add("");
            node.Input.Add(Add("bias", 1, [channels],
                Enumerable.Range(0, channels).Select(i => (i % 5 - 2) / 16f).ToArray()));
        }
        node.Domain = "com.microsoft";
        foreach (var (name, value) in new[] { ("K", k), ("N", channels), ("bits", 4), ("block_size", block), ("accuracy_level", 1) })
            node.Attribute.Add(new AttributeProto { Name = name, Type = AttributeProto.Types.AttributeType.Int, I = value });
        graph.Node.Add(node);
        var x = Enumerable.Range(0, rows * length * k).Select(i => ((13 * i + i / 9) % 31 - 15) / 16f).ToArray();
        return new(model, [Input("x", x, rows, length, k)]);
    }
}
