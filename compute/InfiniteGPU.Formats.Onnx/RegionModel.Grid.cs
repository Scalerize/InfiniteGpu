using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerGrid(GraphProto graph, NodeProto node, GridSampling sample)
    {
        node.Attribute.Add(Integer("align_corners", sample.AlignCorners ? 1 : 0));
        node.Attribute.Add(Label("mode", sample.Interpolation.ToString().ToLowerInvariant()));
        node.Attribute.Add(Label("padding_mode", sample.Padding.ToString().ToLowerInvariant()));
        var instructions = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), instructions);
        string coordinate = node.Input[1];
        string minusOne = Number(-1);

        if (sample.Padding == GridPadding.Reflection)
        {
            // A pair of reflections repeats every four normalized units. Bound distant
            // coordinates before native kernels cast the number of reflections to int.
            // PyTorch reflects first at half-pixel ties, unlike ONNX Runtime's nearest.
            string one = Number(1), two = Number(2);
            string shifted = expr.Call("Abs", [expr.Call("Add", [coordinate, one])]);
            string period = expr.Call("Mod", [shifted, Number(4)], Integer("fmod", 1));
            string folded = expr.Call("Sub", [one, expr.Call("Abs", [expr.Call("Sub", [period, two])])]);
            string threshold = sample.ReflectBeforeRounding ? one : Number(65536);
            string far = expr.Call("Greater", [expr.Call("Abs", [coordinate]), threshold]);
            coordinate = expr.Call("Where", [far, folded, coordinate]);
        }
        else
        {
            // Beyond this interval even the widest cubic footprint lies outside the image.
            coordinate = expr.Call("Clip", [coordinate, Number(-8), Number(8)]);
        }
        // NaN coordinates have no valid integer pixel index. Use the negative grid extremity.
        node.Input[1] = expr.Call("Where", [expr.Call("IsNaN", [coordinate]), minusOne, coordinate]);
        graph.Node.Add(instructions);

        string Number(float value) => expr.Constant(new TensorProto
        {
            DataType = (int)ScalarType.Float32, FloatData = { value }
        });
    }

    private static void LowerAffineGrid(GraphProto graph, NodeProto node, AffineGrid grid)
    {
        node.Attribute.Add(Integer("align_corners", grid.AlignCorners ? 1 : 0));
        var size = new TensorProto
        {
            Name = node.Name + "_size", DataType = (int)ScalarType.Int64,
            Dims = { grid.Size.Length }, Int64Data = { grid.Size }
        };
        graph.Initializer.Add(size);
        node.Input.Add(size.Name);
        if (!grid.AlignCorners || !grid.Size.AsSpan()[2..].Contains(1L)) return;

        // A unit-length affine axis represents its center. Neutralize the column in
        // the transform instead of depending on a backend's one-sample linspace.
        var projection = new TensorProto
        {
            Name = node.Name + "_axes", DataType = (int)ScalarType.Float32, Dims = { grid.Size.Length - 1 }
        };
        for (int i = grid.Size.Length - 1; i >= 2; i--)
            projection.FloatData.Add(grid.Size[i] == 1 ? 0f : 1f);
        projection.FloatData.Add(1);
        graph.Initializer.Add(projection);
        string adjusted = node.Name + "_transform";
        graph.Node.Add(new NodeProto
        {
            OpType = "Mul", Input = { node.Input[0], projection.Name }, Output = { adjusted }
        });
        node.Input[0] = adjusted;
    }
}
