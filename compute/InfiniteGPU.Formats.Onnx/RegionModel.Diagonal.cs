using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerDiagonal(GraphProto graph, NodeProto node, MatrixDiagonal operation, DiagonalLayout layout)
    {
        int serial = 0;
        var addresses = new TensorProto
        {
            Name = node.Name + "_coordinates", DataType = (int)ScalarType.Int64, Dims = { layout.Length, 2 }
        };
        for (long i = 0; i < layout.Length; i++)
        {
            addresses.Int64Data.Add(i - Math.Min(0, operation.Offset));
            addresses.Int64Data.Add(i + Math.Max(0, operation.Offset));
        }
        graph.Initializer.Add(addresses);
        var matrixOrder = layout.MatrixOrder.Select(i => (long)i).ToArray();
        int batch = matrixOrder.Length - 2;
        long[] lineOrder = [batch, .. Enumerable.Range(0, batch).Select(i => (long)i)];
        var source = node.Input[0];
        if (operation.Kind is OperationKind.Diagonal or OperationKind.Trace)
        {
            if (layout.PermuteMatrix) source = Transpose(source, matrixOrder);
            source = Emit("GatherND", [source, addresses.Name]);
            if (layout.PermuteLine) source = Transpose(source, Inverse(lineOrder));
            if (operation.Kind == OperationKind.Trace)
            {
                var wide = Emit("Cast", [source], Integer("to", (int)TensorProto.Types.DataType.Double));
                var sum = Emit("ReduceSum", [wide], Integer("keepdims", 0));
                source = Emit("Cast", [sum], Integer("to", (int)ScalarType.Float32));
            }
        }
        else
        {
            if (operation.Kind != OperationKind.DiagonalScatter)
            {
                var shape = Extent(matrixOrder.Select(axis => layout.Matrix.Dimensions[(int)axis]));
                source = Emit("ConstantOfShape", [shape]);
            }
            else if (layout.PermuteMatrix) source = Transpose(source, matrixOrder);
            var updates = node.Input[^1];
            if (operation.FlattenInput)
                updates = Emit("Reshape", [updates, Extent([layout.Length])]);
            if (operation.Kind == OperationKind.TraceGradient)
                updates = Emit("Expand", [updates, Extent([layout.Length])]);
            if (layout.PermuteLine) updates = Transpose(updates, lineOrder);
            source = Emit("ScatterND", [source, addresses.Name, updates]);
            if (layout.PermuteMatrix) source = Transpose(source, Inverse(matrixOrder));
        }
        // The last producer owns the requested SSA output. No extra copy is necessary.
        graph.Node[^1].Output[0] = node.Output[0];

        static long[] Inverse(long[] permutation)
        {
            var order = new long[permutation.Length];
            for (int i = 0; i < permutation.Length; i++) order[permutation[i]] = i;
            return order;
        }

        string Transpose(string value, long[] order) => Emit("Transpose", [value], Vector("perm", order));

        string Extent(IEnumerable<long> dimensions)
        {
            var shape = new TensorProto { Name = node.Name + "_shape" + serial++, DataType = (int)ScalarType.Int64 };
            shape.Int64Data.AddRange(dimensions);
            shape.Dims.Add(shape.Int64Data.Count);
            graph.Initializer.Add(shape);
            return shape.Name;
        }

        string Emit(string name, string[] arguments, params AttributeProto[] attributes)
        {
            string value = node.Name + "_diagonal" + serial++;
            graph.Node.Add(new NodeProto
            {
                Name = value, OpType = name, Input = { arguments }, Output = { value }, Attribute = { attributes }
            });
            return value;
        }
    }
}
