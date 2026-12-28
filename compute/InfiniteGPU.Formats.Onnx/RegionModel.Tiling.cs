using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerTiling(GraphProto graph, NodeProto node, TensorTiling tile,
        ReadOnlySpan<long> input, ReadOnlySpan<long> output)
    {
        string prefix = node.Name;
        if (tile.Kind == OperationKind.Tile)
        {
            if (tile.Copies.Length > input.Length)
            {
                var padded = new long[tile.Copies.Length];
                padded.AsSpan().Fill(1);
                input.CopyTo(padded.AsSpan(padded.Length - input.Length));
                ReshapeInput(padded);
            }
            node.Input.Add(Shape("repeats", tile.Copies.AsSpan()));
            return;
        }

        // All elements at the selected coordinate form one contiguous inner block.
        // Tiling an inserted singleton duplicates the block without transposing the data.
        int last = tile.Axis.HasValue ? tile.Dimension(input.Length) : input.Length - 1;
        long outer = 1, inner = 1;
        for (int i = 0; i < input.Length; i++)
            if (i <= last) outer = checked(outer * input[i]);
            else inner = checked(inner * input[i]);
        ReshapeInput([outer, 1, inner]);
        string repeated = prefix + "_repeat";
        graph.Node.Add(new NodeProto
        {
            OpType = "Tile", Name = repeated,
            Input = { node.Input[0], Shape("repeats", [1, tile.Copies[0], 1]) }, Output = { repeated }
        });
        node.OpType = "Reshape";
        node.Input[0] = repeated;
        node.Input.Add(Shape("result_shape", output));

        void ReshapeInput(ReadOnlySpan<long> dimensions)
        {
            string name = prefix + "_reshape";
            graph.Node.Add(new NodeProto
            {
                OpType = "Reshape", Name = name,
                Input = { node.Input[0], Shape("input_shape", dimensions) }, Output = { name }
            });
            node.Input[0] = name;
        }

        string Shape(string suffix, ReadOnlySpan<long> dimensions)
        {
            var value = new TensorProto
            {
                Name = $"{prefix}_{suffix}", DataType = (int)ScalarType.Int64, Dims = { dimensions.Length }
            };
            foreach (long d in dimensions) value.Int64Data.Add(d);
            graph.Initializer.Add(value);
            return value.Name;
        }
    }
}
