using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerSum(GraphProto graph, NodeProto node, CumulativeSum sum)
    {
        string prefix = node.Name;
        var axis = new TensorProto
        {
            Name = prefix + "_axis", DataType = (int)ScalarType.Int64, Int64Data = { sum.Axis }
        };
        graph.Initializer.Add(axis);
        var scan = node;
        if (sum.Wide)
        {
            string wide = prefix + "_wide", accumulated = prefix + "_sum";
            graph.Node.Add(new NodeProto
            {
                OpType = "Cast", Name = wide, Input = { node.Input[0] }, Output = { wide },
                Attribute = { Integer("to", (int)ScalarType.Float64) }
            });
            scan = new NodeProto
            {
                OpType = "CumSum", Name = accumulated, Input = { wide }, Output = { accumulated }
            };
            graph.Node.Add(scan);
            node.OpType = "Cast";
            node.Input[0] = accumulated;
            node.Attribute.Add(Integer("to", (int)ScalarType.Float32));
        }
        scan.Input.Add(axis.Name);
        scan.Attribute.Add(Integer("exclusive", sum.Exclusive ? 1 : 0));
        scan.Attribute.Add(Integer("reverse", sum.Reverse ? 1 : 0));
    }

    // Opset 18 has no CumProd. Keep the source order, including zeros, signs and
    // overflow. A log/exp approximation would lose all three properties.
    private static void LowerProduct(GraphProto graph, NodeProto node, CumulativeProduct product,
        TensorSpec input, CancellationToken cancellation)
    {
        string prefix = node.Name;
        int n = product.Length(input.Dimensions.AsSpan());
        int axis = (int)(product.Axis < 0 ? product.Axis + input.Dimensions.Length : product.Axis);
        string source = node.Input[0];
        if (n == 1 && !product.Exclusive)
        {
            node.OpType = "Identity";
            return;
        }
        if (product.Wide)
        {
            string wide = prefix + "_wide";
            graph.Node.Add(new NodeProto
            {
                OpType = "Cast", Name = wide, Input = { source }, Output = { wide },
                Attribute = { Integer("to", (int)ScalarType.Float64) }
            });
            source = wide;
        }
        var split = new NodeProto
        {
            Name = prefix + "_split", OpType = "Split", Input = { source },
            Attribute = { Integer("axis", axis), Integer("num_outputs", n) }
        };
        if (n > 1)
        {
            for (int i = 0; i < n; ++i) split.Output.Add($"{prefix}_x{i}");
            graph.Node.Add(split);
        }

        string? identity = null;
        if (product.Exclusive)
        {
            var one = new TensorProto
            {
                Name = prefix + "_one", DataType = (int)(product.Wide ? ScalarType.Float64 : input.Type)
            };
            if (product.Wide) one.DoubleData.Add(1);
            else if (input.Type == ScalarType.Int64) one.Int64Data.Add(1);
            else one.FloatData.Add(1);
            var extent = new TensorProto
            {
                Name = prefix + "_extent", DataType = (int)ScalarType.Int64, Dims = { input.Dimensions.Length }
            };
            extent.Int64Data.AddRange(input.Dimensions);
            extent.Int64Data[axis] = 1;
            graph.Initializer.Add(one);
            graph.Initializer.Add(extent);
            identity = prefix + "_unit";
            graph.Node.Add(new NodeProto
            {
                Name = identity, OpType = "Expand", Input = { one.Name, extent.Name }, Output = { identity }
            });
        }

        var parts = new string[n];
        string? previous = null;
        for (int i = 0; i < n; ++i)
        {
            cancellation.ThrowIfCancellationRequested();
            int position = product.Reverse ? n - 1 - i : i;
            if (product.Exclusive)
            {
                parts[position] = previous ?? identity!;
                if (i == n - 1) break;
            }
            string part = split.Output[position];
            if (previous != null)
            {
                string next = $"{prefix}_p{i}";
                graph.Node.Add(new NodeProto
                {
                    Name = next, OpType = "Mul", Input = { previous, part }, Output = { next }
                });
                part = next;
            }
            previous = part;
            if (!product.Exclusive) parts[position] = part;
        }
        node.Input.Clear();
        var result = node;
        if (product.Wide)
        {
            string accumulated = prefix + "_product";
            result = new NodeProto { Name = accumulated, Output = { accumulated } };
            graph.Node.Add(result);
            node.OpType = "Cast";
            node.Input.Add(accumulated);
            node.Attribute.Add(Integer("to", (int)ScalarType.Float32));
        }
        result.OpType = n == 1 ? "Identity" : "Concat";
        result.Input.AddRange(parts);
        if (n != 1) result.Attribute.Add(Integer("axis", axis));
    }
}
