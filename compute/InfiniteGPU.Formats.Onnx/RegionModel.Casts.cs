using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    // A native DirectML Cast to bool can truncate fractions and high bits before the
    // comparison. Compare in the input type instead. Both signed zeroes are false.
    internal static void LowerBooleanCast(GraphProto graph, NodeProto node, ScalarType source,
        Func<string, string>? newNode = null, Func<string, string>? newValue = null)
    {
        string zero = newValue?.Invoke("zero") ?? $"{node.Name}_zero";
        string test = newNode?.Invoke("iszero") ?? $"{node.Name}_iszero";
        var scalar = new TensorProto { Name = zero, DataType = (int)source };
        switch (source)
        {
            case ScalarType.Float32: scalar.FloatData.Add(0); break;
            case ScalarType.Int64: scalar.Int64Data.Add(0); break;
            default: throw new NotSupportedException("Unsupported truth conversion.");
        }
        graph.Initializer.Add(scalar);
        graph.Node.Add(new NodeProto
        {
            Name = test, Domain = node.Domain, OpType = "Equal",
            Input = { node.Input[0], zero }, Output = { test }
        });

        node.OpType = "Not";
        node.Attribute.Clear();
        node.Input.Clear();
        node.Input.Add(test);
    }
}
