using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    // The rank-one MatMul path in DirectML 1.24.4 can silently return
    // incorrect values. Spell out the promotions defined by the ONNX contract.
    internal static void LowerVectorProduct(GraphProto graph, NodeProto node, int leftRank, int rightRank,
        long opset = 18, Func<string, string>? newNode = null, Func<string, string>? newAxis = null)
    {
        if (leftRank != 1 && rightRank != 1) return;
        var ranks = new MatMulRanks(leftRank, rightRank);
        var squeeze = new List<long>(2);
        if (ranks.LeftVector) Promote(0, 0, ranks.RowAxis);
        if (ranks.RightVector) Promote(1, 1, ranks.ColumnAxis);
        string product = newNode?.Invoke("matmul") ?? $"{node.Name}_matmul";
        graph.Node.Add(new NodeProto
        {
            Name = product, Domain = node.Domain, OpType = "MatMul",
            Input = { node.Input[0], node.Input[1] }, Output = { product }
        });
        node.OpType = "Squeeze";
        node.Input.Clear();
        node.Input.Add(product);
        AddAxes(node, squeeze, "axes");

        void Promote(int slot, long inserted, int removed)
        {
            string name = newNode?.Invoke("vector") ?? $"{node.Name}_vector_{slot}";
            var reshape = new NodeProto
            {
                Name = name, Domain = node.Domain, OpType = "Unsqueeze",
                Input = { node.Input[slot] }, Output = { name }
            };
            AddAxes(reshape, [inserted], "axis");
            graph.Node.Add(reshape);
            node.Input[slot] = name;
            squeeze.Add(removed);
        }

        void AddAxes(NodeProto operation, List<long> axes, string suffix)
        {
            if (opset < 13)
            {
                operation.Attribute.Add(new AttributeProto
                {
                    Name = "axes", Type = AttributeProto.Types.AttributeType.Ints, Ints = { axes }
                });
                return;
            }
            string name = newAxis?.Invoke(suffix) ?? $"{operation.Name}_{suffix}";
            graph.Initializer.Add(new TensorProto
            {
                Name = name, DataType = (int)ScalarType.Int64,
                Dims = { axes.Count }, Int64Data = { axes }
            });
            operation.Input.Add(name);
        }
    }

    private static void LowerBroadcastProduct(GraphProto graph, NodeProto node, string left, string right, string output)
    {
        if (left.Length == 1 && right.Length == 1 && output.Length == 2)
        {
            if (output[0] == right[0]) (node.Input[0], node.Input[1]) = (node.Input[1], node.Input[0]);
            LowerProduct(graph, node, new AffineProduct(OperationKind.OuterProduct));
            return;
        }

        node.OpType = "Mul";
        Align(0, left);
        Align(1, right);

        void Align(int index, string axes)
        {
            string prefix = $"{node.Name}_align_{index}";
            var present = output.Where(axes.Contains).ToArray();
            if (!axes.AsSpan().SequenceEqual(present))
            {
                string name = prefix + "_transpose";
                graph.Node.Add(new NodeProto
                {
                    Name = name, OpType = "Transpose", Input = { node.Input[index] }, Output = { name },
                    Attribute = { new AttributeProto { Name = "perm", Type = AttributeProto.Types.AttributeType.Ints,
                        Ints = { present.Select(c => (long)axes.IndexOf(c)) } } }
                });
                node.Input[index] = name;
            }
            if (output.Length == axes.Length) return;
            var missing = new TensorProto
            {
                Name = prefix + "_axes", DataType = (int)ScalarType.Int64,
                Dims = { output.Length - axes.Length }
            };
            for (int i = 0; i < output.Length; i++)
                if (!axes.Contains(output[i])) missing.Int64Data.Add(i);
            graph.Initializer.Add(missing);
            graph.Node.Add(new NodeProto
            {
                Name = prefix, OpType = "Unsqueeze", Input = { node.Input[index], missing.Name }, Output = { prefix }
            });
            node.Input[index] = prefix;
        }
    }

    private static void LowerProduct(GraphProto graph, NodeProto node, AffineProduct product)
    {
        string left = node.Input[0], right = node.Input[1];
        if (product.Outer)
        {
            left = Emit("Unsqueeze", "column", left, Axis(1));
            if (!product.HasAddend)
            {
                node.OpType = "Mul";
                node.Input[0] = left;
                return;
            }
        }
        // Explicit column promotion also applies when the product has an addend.
        string? column = product.Kind == OperationKind.AddMatrixVector ? Axis(1) : null;
        if (column != null) right = Emit("Unsqueeze", "column", right, column);
        string result = Emit(product.Outer ? "Mul" : "MatMul", "product", left, right);
        if (column != null) result = Emit("Squeeze", "vector", result, column);
        if (product.Kind == OperationKind.AddBatchSum)
        {
            result = Emit("ReduceSum", "sum", result, Axis(0));
            graph.Node[^1].Attribute.Add(Integer("keepdims", 0));
        }
        string addend = node.Input[2];
        node.Input.Clear();
        result = Scale(result, product.Alpha, "alpha");
        if (product.Beta == 0)
        {
            // ATen ignores even NaNs and infinities in the addend when beta is zero.
            string mask = $"{node.Name}_ignore";
            graph.Initializer.Add(new TensorProto { Name = mask, DataType = (int)ScalarType.Bool, Int32Data = { 0 } });
            node.OpType = "Where";
            node.Input.Add(mask);
        }
        else
        {
            node.OpType = "Add";
            addend = Scale(addend, product.Beta, "beta");
        }
        node.Input.Add(addend);
        node.Input.Add(result);

        string Scale(string value, float factor, string id)
        {
            if (factor == 1) return value;
            string name = $"{node.Name}_{id}";
            graph.Initializer.Add(new TensorProto
            {
                Name = name, DataType = (int)ScalarType.Float32, FloatData = { factor }
            });
            return Emit("Mul", $"scaled_{id}", value, name);
        }

        string Axis(long axis)
        {
            string name = $"{node.Name}_axis";
            graph.Initializer.Add(new TensorProto
            {
                Name = name, DataType = (int)ScalarType.Int64, Dims = { 1 }, Int64Data = { axis }
            });
            return name;
        }

        string Emit(string operation, string suffix, string first, string second)
        {
            string name = $"{node.Name}_{suffix}";
            graph.Node.Add(new NodeProto
            {
                Name = name, OpType = operation, Input = { first, second }, Output = { name }
            });
            return name;
        }
    }
}
