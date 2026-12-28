using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerWindow(GraphProto graph, NodeProto node, SlidingWindow window,
        WindowLayout layout, CancellationToken cancellation)
    {
        int rank = layout.Original.Dimensions.Length;
        var addresses = new TensorProto
        {
            Name = node.Name + "_coordinates", DataType = (int)ScalarType.Int64,
            Dims = { layout.Count, window.Size }
        };
        if (window.Reverse) addresses.Dims.Add(1);
        for (int i = 0; i < layout.Count; ++i)
        {
            cancellation.ThrowIfCancellationRequested();
            for (int j = 0; j < window.Size; ++j) addresses.Int64Data.Add(i * window.Step + j);
        }
        graph.Initializer.Add(addresses);
        if (!window.Reverse)
        {
            node.OpType = "Gather";
            node.Attribute.Add(Integer("axis", layout.Axis));
            node.Input.Add(addresses.Name);
            if (layout.Transpose)
                FinishWithTranspose([.. Enumerable.Range(0, rank + 1).Where(i => i != layout.Axis + 1), layout.Axis + 1]);
            return;
        }

        // Scatter on the leading axis to avoid duplicating coordinates for
        // every batch or channel. Uncovered positions retain their zero value.
        int[] rest = [.. Enumerable.Range(0, rank).Where(i => i != layout.Axis)];
        var shape = new TensorProto
        {
            Name = node.Name + "_destination", DataType = (int)ScalarType.Int64, Dims = { rank },
            Int64Data = { layout.Original.Dimensions[layout.Axis] }
        };
        foreach (int i in rest) shape.Int64Data.Add(layout.Original.Dimensions[i]);
        graph.Initializer.Add(shape);
        string zeros = node.Name + "_zeros";
        graph.Node.Add(new NodeProto
            { Name = zeros, OpType = "ConstantOfShape", Input = { shape.Name }, Output = { zeros } });
        string updates = node.Input[0];
        if (layout.Transpose)
        {
            string moved = node.Name + "_windows";
            graph.Node.Add(new NodeProto
            {
                Name = moved, OpType = "Transpose", Input = { updates }, Output = { moved },
                Attribute = { Vector("perm", new[] { layout.Axis, rank }.Concat(rest).Select(i => (long)i)) }
            });
            updates = moved;
        }
        node.OpType = "ScatterND";
        node.Input[0] = zeros;
        node.Input.Add(addresses.Name);
        node.Input.Add(updates);
        if (window.Step < window.Size)
            node.Attribute.Add(new AttributeProto { Name = "reduction", Type = AttributeProto.Types.AttributeType.String,
                S = ByteString.CopyFromUtf8("add") });
        if (layout.Axis != 0)
            FinishWithTranspose([.. Enumerable.Range(1, layout.Axis), 0, .. Enumerable.Range(layout.Axis + 1, rank - layout.Axis - 1)]);

        void FinishWithTranspose(int[] permutation)
        {
            string value = node.Name + "_gathered";
            graph.Node.Add(new NodeProto
            {
                Name = value, OpType = node.OpType, Input = { node.Input }, Output = { value },
                Attribute = { node.Attribute }
            });
            node.OpType = "Transpose";
            node.Input.Clear();
            node.Input.Add(value);
            node.Attribute.Clear();
            node.Attribute.Add(Vector("perm", permutation.Select(i => (long)i)));
        }
    }
}
