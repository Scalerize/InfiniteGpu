using Onnx;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

internal sealed partial record ArchitectureFixture
{
    // One large immutable rotation, one invariant activation, an absolute
    // step index and a different remainder on the row and iteration axes.
    internal static ArchitectureFixture Rotation(bool start = true, bool invariant = true, int steps = 7)
    {
        const int width = 128;
        var model = Model("recurrence");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, "batch", width));
        graph.Initializer.Add(new TensorProto { Name = "trips", DataType = 7, Int64Data = { steps } });
        graph.Initializer.Add(new TensorProto { Name = "enabled", DataType = 9, Int32Data = { start ? 1 : 0 } });
        var matrix = new float[width * width];
        for (int i = 0; i < width; ++i) matrix[i * width + (i + 1) % width] = 1;
        graph.Initializer.Add(new TensorProto
        {
            Name = "matrix", DataType = 1, Dims = { width, width }, FloatData = { matrix }
        });
        var cast = Op("Cast", ["i"], "step");
        cast.Attribute.Add(Int("to", 1));
        var body = new GraphProto
        {
            Name = "rotation",
            Input = { Tensor("i", 7), Tensor("condition", 9), Tensor("state", 1, "batch", width) },
            Output = { Tensor("continue", 9), Tensor("next", 1, "batch", width) },
            Node = { Op("Identity", ["condition"], "continue"), Op("MatMul", ["state", "matrix"], "rotated"), cast }
        };
        if (invariant)
        {
            graph.Node.Add(Op("Relu", ["x"], "shift"));
            body.Node.Add(Op("Add", ["rotated", "shift"], "biased"));
        }
        body.Node.Add(Op("Add", [invariant ? "biased" : "rotated", "step"], "next"));
        var loop = Op("Loop", ["trips", "enabled", "x"], "result");
        loop.Attribute.Add(new AttributeProto { Name = "body", Type = AttributeProto.Types.AttributeType.Graph, G = body });
        graph.Node.Add(loop);
        graph.Output.Add(Tensor("result", 1, "batch", width));

        var input = Values(Rows * width, 27);
        var expected = input.ToArray();
        for (int step = 0; start && step < steps; ++step)
        for (int row = 0; row < Rows; ++row)
        {
            int offset = row * width;
            float last = expected[offset + width - 1];
            for (int index = offset + width - 1; index >= offset; --index)
            {
                float value = index == offset ? last : expected[index - 1];
                expected[index] = value + (invariant ? Math.Max(0, input[index]) : 0) + step;
            }
        }
        return new(model, [Input("x", input, Rows, width)], [Input("result", expected, Rows, width)]);
    }
}
