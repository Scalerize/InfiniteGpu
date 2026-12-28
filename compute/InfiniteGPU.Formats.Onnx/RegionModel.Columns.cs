using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerColumns(GraphProto graph, NodeProto node, ImageColumns op,
        ColumnLayout layout, CancellationToken cancellation)
    {
        int serial = 0;
        var y = op.Rows;
        var x = op.Columns;
        string value = node.Input[0];
        long[] padding = [y.Before, x.Before, y.After, x.After];
        if (op.Fold)
        {
            if (!layout.Batched)
                value = Emit("Reshape", [value, VectorInput([1, .. layout.Patches.Dimensions])]);
            string[] arguments = [value, VectorInput([op.Height, op.Width]), VectorInput([y.Kernel, x.Kernel])];
            AttributeProto[] options = [Vector("strides", [y.Stride, x.Stride]),
                Vector("dilations", [y.Dilation, x.Dilation]), Vector("pads", padding)];
            if (layout.Batched) Finish("Col2Im", arguments, options);
            else Finish("Reshape", [Emit("Col2Im", arguments, options), VectorInput(layout.Image.Dimensions.AsSpan())]);
            return;
        }

        if (padding.Any(p => p != 0))
        {
            int rank = layout.Image.Dimensions.Length;
            var pads = new long[2 * rank];
            pads[rank - 2] = y.Before;
            pads[rank - 1] = x.Before;
            pads[^2] = y.After;
            pads[^1] = x.After;
            value = Emit("Pad", [value, VectorInput(pads)]);
        }
        value = Emit("Reshape", [value, VectorInput([layout.Batch, layout.Channels, layout.PaddedHeight * layout.PaddedWidth])]);
        var patch = Offsets(layout.Rows, layout.Columns, y.Stride, x.Stride, false);
        var kernel = Offsets(y.Kernel, x.Kernel, y.Dilation, x.Dilation, true);
        var positions = Emit("Add", [patch, kernel]);
        var selected = Emit("Gather", [value, positions], Integer("axis", 2));
        Finish("Reshape", [selected, VectorInput(layout.Patches.Dimensions.AsSpan())]);

        string Offsets(long height, long width, long down, long across, bool column)
        {
            var tensor = new TensorProto
            {
                Name = node.Name + "_index" + serial++, DataType = (int)ScalarType.Int64,
                Dims = { column ? width * height : 1, column ? 1 : width * height }
            };
            for (int i = 0; i < height; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                for (int j = 0; j < width; j++)
                    tensor.Int64Data.Add(i * down * layout.PaddedWidth + j * across);
            }
            graph.Initializer.Add(tensor);
            return tensor.Name;
        }

        string VectorInput(ReadOnlySpan<long> numbers)
        {
            var tensor = new TensorProto
            {
                Name = node.Name + "_vector" + serial++, DataType = (int)ScalarType.Int64, Dims = { numbers.Length }
            };
            foreach (long number in numbers) tensor.Int64Data.Add(number);
            graph.Initializer.Add(tensor);
            return tensor.Name;
        }

        string Emit(string operation, string[] arguments, params AttributeProto[] options)
        {
            string result = node.Name + "_patch" + serial++;
            graph.Node.Add(new NodeProto
            {
                Name = result, OpType = operation, Input = { arguments }, Output = { result }, Attribute = { options }
            });
            return result;
        }

        void Finish(string operation, string[] arguments, params AttributeProto[] options)
        {
            node.OpType = operation;
            node.Input.Clear();
            node.Input.AddRange(arguments);
            node.Attribute.AddRange(options);
        }
    }
}
