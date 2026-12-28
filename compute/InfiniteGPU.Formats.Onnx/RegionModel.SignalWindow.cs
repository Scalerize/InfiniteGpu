using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerSignalWindow(GraphProto graph, NodeProto node, SignalWindow window)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string Scalar(float x) => expr.Constant(new TensorProto { DataType = 1, FloatData = { x } });
        string Binary(string op, string left, string right) => expr.Call(op, [left, right]);
        string output = node.Output[0];
        if (window.Length == 1)
        {
            expr.Assign(output, "Constant", [], OnnxExpression.Value(
                new TensorProto { DataType = 1, Dims = { 1 }, FloatData = { 1 } }));
            graph.Node.AddRange(nodes);
            return;
        }

        string index = expr.Call("Range", [Scalar(0), Scalar(window.Length), Scalar(1)]);
        if (window.Kind is OperationKind.BartlettWindow or OperationKind.KaiserWindow)
        {
            string one = Scalar(1);
            string relative = Binary("Sub", Binary("Mul", index, Scalar(2f / window.Denominator)), one);
            if (window.Kind == OperationKind.BartlettWindow)
                expr.Assign(output, "Sub", [one, expr.Call("Abs", [relative])]);
            else
            {
                string argument = Binary("Max", Scalar(0), Binary("Sub", one, Binary("Mul", relative, relative)));
                // For |beta| <= 20, normalize the positive series for I0 in FP64.
                // Horner evaluation over [0,1] needs no per-element Bessel function.
                Span<double> coefficients = stackalloc double[SignalWindow.KaiserOrder + 1];
                double factor = (double)window.Beta * window.Beta * .25;
                double total = PointwiseModel.BesselSeries(coefficients, 0, factor);
                string sum = Scalar((float)(coefficients[^1] / total));
                for (int i = coefficients.Length - 2; i > 0; --i)
                    sum = Binary("Add", Binary("Mul", argument, sum), Scalar((float)(coefficients[i] / total)));
                expr.Assign(output, "Add", [Binary("Mul", argument, sum), Scalar((float)(1 / total))]);
            }
        }
        else
        {
            string angle = Binary("Mul", index, Scalar((float)(2 * Math.PI / window.Denominator)));
            string harmonic = Binary("Mul", Scalar(window.Beta), expr.Call("Cos", [angle]));
            if (window.Kind == OperationKind.BlackmanWindow)
            {
                string first = Binary("Sub", Scalar(window.Alpha), harmonic);
                string second = expr.Call("Cos", [Binary("Add", angle, angle)]);
                expr.Assign(output, "Add", [first, Binary("Mul", Scalar(.08f), second)]);
            }
            else expr.Assign(output, "Sub", [Scalar(window.Alpha), harmonic]);
        }
        graph.Node.AddRange(nodes);
    }
}
