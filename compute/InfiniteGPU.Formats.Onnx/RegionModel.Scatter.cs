using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    // Convert equally shaped ATen indices to a single ONNX index tensor. No
    // coordinate values become part of the compilation or session cache key.
    private static void PackCoordinates(GraphProto graph, NodeProto node, int columns)
    {
        string prefix = node.Name + "_coordinates";
        string axis = prefix + "_axis";
        graph.Initializer.Add(new TensorProto
        {
            Name = axis, DataType = (int)ScalarType.Int64, Dims = { 1 }, Int64Data = { -1 }
        });
        var packed = new NodeProto { OpType = "Concat", Name = prefix, Output = { prefix } };
        for (int c = 1; c <= columns; ++c)
        {
            string value = prefix + "_" + c;
            graph.Node.Add(new NodeProto
            {
                OpType = "Unsqueeze", Name = value, Input = { node.Input[1], axis }, Output = { value }
            });
            node.Input.RemoveAt(1);
            packed.Input.Add(value);
        }
        if (columns > 1)
        {
            packed.Attribute.Add(Integer("axis", -1));
            graph.Node.Add(packed);
        }
        node.Input.Insert(1, columns == 1 ? packed.Input[0] : prefix);
    }

    // Keep indices and scalar values as real graph inputs. A large broadcast
    // must never turn into a model initializer sent across the broker.
    private static void ExpandScatter(GraphProto graph, NodeProto node, IndexedOperation op,
        TensorSpec data, TensorSpec indices)
    {
        var target = RegionShapes.ScatterWindow(op, data, indices);
        string shape = Constant("window", target.Dimensions.AsSpan());
        if (op.AxisVector)
        {
            long[] singleton = Enumerable.Repeat(1L, data.Dimensions.Length).ToArray();
            int axis = (int)(op.Axis < 0 ? op.Axis + singleton.Length : op.Axis);
            singleton[axis] = indices.Dimensions[0];
            Insert(1, "Reshape", Constant("vector", singleton));
            Insert(1, "Expand", shape);
        }
        if (op.ScalarUpdate) Insert(2, "Expand", shape);

        void Insert(int slot, string operation, string extent)
        {
            string name = $"{node.Name}_{operation}_{slot}";
            graph.Node.Add(new NodeProto
            {
                OpType = operation, Name = name, Input = { node.Input[slot], extent }, Output = { name }
            });
            node.Input[slot] = name;
        }

        string Constant(string suffix, ReadOnlySpan<long> dimensions)
        {
            var value = new TensorProto
            {
                Name = $"{node.Name}_{suffix}", DataType = (int)ScalarType.Int64, Dims = { dimensions.Length }
            };
            foreach (long d in dimensions) value.Int64Data.Add(d);
            graph.Initializer.Add(value);
            return value.Name;
        }
    }
}
