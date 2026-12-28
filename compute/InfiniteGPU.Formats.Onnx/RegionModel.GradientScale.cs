using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerScale(GraphProto graph, NodeProto node, GradientScale op)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        var x = node.Input;
        string Float(float value) => expr.Constant(new TensorProto
            { DataType = (int)ScalarType.Float32, FloatData = { value } });
        string Int(int value) => expr.Constant(new TensorProto
            { DataType = (int)ScalarType.Int32, Int32Data = { value } });
        string Invalid(string value) => expr.Call("Or", [expr.Call("IsInf", [value]),expr.Call("IsNaN", [value])]);
        if (op.Stage == GradientScaleStage.Unscale)
            expr.Assign(node.Output[0], "Mul", [x[0],x[1]]);
        else if (op.Stage == GradientScaleStage.Overflow)
        {
            // Scan the *original* gradients. A finite input can overflow
            // independently while multiplying by the inverse scale.
            string zero = expr.Constant(new TensorProto { DataType = (int)ScalarType.Int64, Int64Data = { 0 } });
            string? found = null;
            for (int i = 0; i < x.Count - 1; ++i)
            {
                string mask = expr.Cast(Invalid(x[i]), (int)ScalarType.Int64);
                string sum = expr.Call("ReduceSum", [mask], Integer("keepdims", 0));
                string any = expr.Call("Greater", [sum,zero]);
                found = found == null ? any : expr.Call("Or", [found,any]);
            }
            expr.Assign(node.Output[0], "Where", [found!,Float(1),x[^1]]);
        }
        else
        {
            string reset = expr.Call("Not", [expr.Call("Equal", [x[2],Float(0)])]);
            string next = expr.Call("Add", [x[1],Int(1)]);
            string ready = expr.Call("Equal", [next,Int(op.Interval)]);
            if (op.Stage == GradientScaleStage.Counter)
                expr.Assign(node.Output[0], "Where", [expr.Call("Or", [reset,ready]),Int(0),next]);
            else
            {
                string candidate = expr.Call("Mul", [x[0],Float(op.Growth)]);
                string grow = expr.Call("And", [ready,expr.Call("Not", [Invalid(candidate)])]);
                string normal = expr.Call("Where", [grow,candidate,x[0]]);
                expr.Assign(node.Output[0], "Where", [reset,expr.Call("Mul", [x[0],Float(op.Backoff)]),normal]);
            }
        }
        graph.Node.AddRange(nodes);
    }
}
