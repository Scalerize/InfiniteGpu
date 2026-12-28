using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerQuantile(GraphProto graph, NodeProto node, TensorQuantile op, QuantileLayout layout)
    {
        var nodes = new List<NodeProto>();
        var names = new RegionNames(node.Name);
        var e = new OnnxExpression(node.Domain, names, nodes);
        string Scalar(float x) => e.Constant(new TensorProto { DataType = 1, FloatData = { x } });
        string input = node.Input[0];
        if (layout.Permutation.Length != 0)
            input = e.Call("Transpose", [input], new AttributeProto { Name = "perm",
                Type = AttributeProto.Types.AttributeType.Ints, Ints = { layout.Permutation } });
        string matrix = e.Call("Reshape", [input, e.Vector(layout.Rows, layout.Width)]);
        string q = e.Call("Reshape", [node.Input[1], e.Vector(1, layout.Queries)]);
        string nan = e.Call("IsNaN", [matrix]);
        string bad = e.Call("ReduceSum", [e.Cast(nan, 1), e.Vector(1)], Integer("keepdims", 1));
        string safe = e.Call("Where", [nan, Scalar(float.PositiveInfinity), matrix]);
        string sorted = names.NewNode("sorted");
        nodes.Add(new NodeProto
        {
            Domain = node.Domain, OpType = "TopK", Input = { safe, e.Vector(layout.Width) },
            Output = { sorted, names.NewNode("indices") },
            Attribute = { Integer("axis", 1), Integer("largest", 0), Integer("sorted", 1) }
        });
        string zero = Scalar(0), one = Scalar(1);
        string valid = e.Call("Sub", [Scalar(layout.Width), bad]);
        string empty = op.IgnoreNaN ? e.Call("Equal", [valid, zero]) : e.Call("Greater", [bad, zero]);
        string last = e.Call("Max", [zero, e.Call("Sub", [valid, one])]);
        string location = e.Call("Mul", [q, last]);
        string Gather(string index) => e.Call("GatherElements", [sorted, e.Cast(index, 7)], Integer("axis", 1));

        string Interpolate()
        {
            string low = e.Call("Floor", [location]);
            string a = Gather(low), b = Gather(e.Call("Ceil", [location]));
            string half = Scalar(.5f);
            string weight = op.Method == QuantileInterpolation.Midpoint ? half : e.Call("Sub", [location, low]);
            // ATen lerp uses the nearer endpoint to reduce floating-point cancellation.
            string span = e.Call("Sub", [b, a]);
            string forward = e.Call("Add", [a, e.Call("Mul", [weight, span])]);
            string reverse = e.Call("Sub", [b, e.Call("Mul", [e.Call("Sub", [one, weight]), span])]);
            return e.Call("Where", [e.Call("Less", [weight, half]), forward, reverse]);
        }

        string value = op.Method switch
        {
            QuantileInterpolation.Lower => Gather(e.Call("Floor", [location])),
            QuantileInterpolation.Higher => Gather(e.Call("Ceil", [location])),
            QuantileInterpolation.Nearest => Gather(e.Call("Round", [location])),
            _ => Interpolate()
        };
        string masked = e.Call("Where", [empty, Scalar(float.NaN), value]);
        string ordered = e.Call("Transpose", [masked], new AttributeProto
            { Name = "perm", Type = AttributeProto.Types.AttributeType.Ints, Ints = { 1, 0 } });
        e.Assign(node.Output[0], "Reshape", [ordered, e.Vector(layout.Output.Dimensions.ToArray())]);
        graph.Node.AddRange(nodes);
    }
}
