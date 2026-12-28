using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerSelection(GraphProto graph, NodeProto node, RankedSelection selection, string? pairedIndices)
    {
        string prefix = node.Name + "_";
        string input = node.Input[0], output = node.Output[0];
        string indices = pairedIndices ?? (selection.Indices ? output : prefix + "indices");
        string values = selection.Indices ? prefix + "values" : output;
        string Emit(string operation, string name, string[] inputs, params AttributeProto[] attributes)
        {
            string target = prefix + name;
            graph.Node.Add(new NodeProto
            {
                OpType = operation, Name = target, Input = { inputs }, Output = { target }, Attribute = { attributes }
            });
            return target;
        }

        string Constant(string name, double value)
        {
            var tensor = new TensorProto
            {
                Name = prefix + name, DataType = (int)TensorProto.Types.DataType.Double, DoubleData = { value }
            };
            graph.Initializer.Add(tensor);
            return tensor.Name;
        }

        var count = new TensorProto
        {
            Name = prefix + "count", DataType = (int)ScalarType.Int64, Dims = { 1 }, Int64Data = { selection.Count }
        };
        graph.Initializer.Add(count);
        if (selection.NaNsHigh)
        {
            // Ranking in FP64 makes room for two distinct keys above every finite FP32 number.
            // Fetch values from the original tensor so their payloads and signed zeros survive.
            string wide = Emit("Cast", "wide", [input], Integer("to", (int)TensorProto.Types.DataType.Double));
            string infinity = Emit("IsInf", "positive", [input], Integer("detect_negative", 0));
            string nan = Emit("IsNaN", "nan", [input]);
            string numeric = Emit("Where", "numeric", [infinity, Constant("infinity_key", 2d * float.MaxValue), wide]);
            node.Input[0] = Emit("Where", "keys", [nan, Constant("nan_key", double.MaxValue), numeric]);
        }
        node.Input.Add(count.Name);
        node.Output[0] = selection.NaNsHigh ? prefix + "rank" : values;
        node.Output.Add(indices);
        node.Attribute.Add(Integer("axis", selection.Axis));
        node.Attribute.Add(Integer("largest", selection.Largest ? 1 : 0));
        node.Attribute.Add(Integer("sorted", selection.Sorted ? 1 : 0));
        graph.Node.Add(node);
        if (selection.NaNsHigh && !selection.Indices)
            graph.Node.Add(new NodeProto
            {
                Name = prefix + "restore", OpType = "GatherElements", Input = { input, indices },
                Output = { values }, Attribute = { Integer("axis", selection.Axis) }
            });
    }
}
