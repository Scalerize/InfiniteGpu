using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerPaddingGradient(GraphProto graph, NodeProto node, PaddingGradientLayout layout,
        CancellationToken cancellation)
    {
        var addresses = new TensorProto
        {
            Name = node.Name + "_coordinates", DataType = (int)ScalarType.Int64,
            Dims = { layout.PaddedVolume, 1 }
        };
        for (int i = 0; i < layout.PaddedVolume; ++i)
        {
            if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
            addresses.Int64Data.Add(layout.SourceIndex(i));
        }
        graph.Initializer.Add(addresses);
        string shape = Emit("Shape", "shape", node.Input[1]);
        string flat = Emit("Reshape", "updates", node.Input[0], Matrix("input", layout.Planes, layout.PaddedVolume));
        string updates = Emit("Transpose", "positions", flat);
        string zeros = Emit("ConstantOfShape", "zeros", Matrix("destination", layout.Volume, layout.Planes));
        string sum = Emit("ScatterND", "sum", zeros, addresses.Name, updates);
        graph.Node[^1].Attribute.Add(new AttributeProto { Name = "reduction",
            Type = AttributeProto.Types.AttributeType.String, S = ByteString.CopyFromUtf8("add") });
        string values = Emit("Transpose", "planes", sum);
        node.OpType = "Reshape";
        node.Input.Clear();
        node.Input.Add(values);
        node.Input.Add(shape);

        string Matrix(string suffix, int rows, int columns)
        {
            var tensor = new TensorProto
            {
                Name = node.Name + "_" + suffix, DataType = (int)ScalarType.Int64,
                Dims = { 2 }, Int64Data = { rows, columns }
            };
            graph.Initializer.Add(tensor);
            return tensor.Name;
        }

        string Emit(string operation, string suffix, params string[] operands)
        {
            string value = node.Name + "_" + suffix;
            graph.Node.Add(new NodeProto
                { OpType = operation, Name = value, Input = { operands }, Output = { value } });
            return value;
        }
    }
}
