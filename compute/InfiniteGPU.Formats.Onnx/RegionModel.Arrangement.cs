using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerArrangement(GraphProto graph, NodeProto node, PortableOperation operation,
        TensorSpec[] inputs, CancellationToken cancellation)
    {
        int serial = 0;
        if (operation is FlatSection section)
        {
            string line = Emit("Slice", [node.Input[0], Index([section.Offset]), Index([section.End])], false);
            if (section.Shape.IsEmpty) Emit("Squeeze", [line, Index([0])], true);
            else Emit("Reshape", [line, Index(section.Shape.AsSpan())], true);
            return;
        }
        if (operation is CombinationRows pairs)
        {
            long length = inputs[0].Dimensions[0];
            int rows = pairs.Count(length);
            int width = pairs.Width;
            long gap = pairs.Replacement ? 0 : 1;
            Span<long> row = stackalloc long[width];
            for (int i = 0; i < width; ++i) row[i] = i * gap;
            var positions = new TensorProto
            {
                Name = node.Name + "_positions", DataType = (int)ScalarType.Int64, Dims = { rows, width }
            };
            for (int r = 0; r < rows; ++r)
            {
                if ((r & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                for (int i = 0; i < width; ++i) positions.Int64Data.Add(row[i]);
                if (r + 1 == rows) break;
                int p = width - 1;
                while (p >= 0 && row[p] == length - 1 - (width - 1 - p) * gap) --p;
                if (p < 0) throw new InvalidDataException("Combination count is inconsistent.");
                ++row[p];
                for (int i = p + 1; i < width; ++i) row[i] = row[i - 1] + gap;
            }
            graph.Initializer.Add(positions);
            Emit("Gather", [node.Input[0], positions.Name], true, Integer("axis", 0));
            return;
        }
        if (operation is MeshCoordinate mesh)
        {
            string grid = Index(mesh.Shape.AsSpan());
            Coordinate(0, mesh.Axis, mesh.Shape.Length, grid, true);
            return;
        }
        if (operation is ChunkConcatenation chunk)
        {
            int dimensions = inputs[0].Dimensions.Length;
            int axis = (int)(chunk.Axis < 0 ? chunk.Axis + dimensions : chunk.Axis);
            var outputs = new string[inputs.Length];
            for (int i = 0; i < inputs.Length; ++i)
            {
                cancellation.ThrowIfCancellationRequested();
                var source = inputs[i].Dimensions.AsSpan();
                var padding = new long[2 * dimensions];
                padding[axis + dimensions] = (chunk.Chunks - source[axis] % chunk.Chunks) % chunk.Chunks;
                string padded = Emit("Pad", [node.Input[i], Index(padding)], false);
                outputs[i] = Emit("Reshape", [padded, Index([.. source[..axis], chunk.Chunks, -1])], false);
            }
            Emit("Concat", outputs, true, Integer("axis", axis + 1));
            return;
        }
        if (operation is SequenceAssembly assembly)
        {
            int n = inputs.Length;
            var outputs = new string[n];
            long axis = 0;
            switch (assembly.Kind)
            {
                case OperationKind.FlattenDense:
                    string flat = Index([-1]);
                    for (int i = 0; i < n; ++i)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        outputs[i] = Emit("Reshape", [node.Input[i], flat], false);
                    }
                    break;
                case OperationKind.CartesianProduct:
                    axis = 1;
                    string grid = Index([.. inputs.Select(t => t.Dimensions[0])]);
                    string column = Index([-1, 1]);
                    for (int i = 0; i < n; ++i)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        outputs[i] = Emit("Reshape", [Coordinate(i, i, n, grid, false), column], false);
                    }
                    break;
                case OperationKind.BlockDiagonal:
                    long total = inputs.Sum(t => AssemblyLayout.Matrix(t).Width);
                    long offset = 0;
                    for (int i = 0; i < n; ++i)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var (h, w) = AssemblyLayout.Matrix(inputs[i]);
                        string matrix = Emit("Reshape", [node.Input[i], Index([h, w])], false);
                        outputs[i] = Emit("Pad", [matrix, Index([0, offset, 0, total - offset - w])], false);
                        offset += w;
                    }
                    break;
                default: throw new NotSupportedException("Unknown tensor assembly.");
            }
            Emit("Concat", outputs, true, Integer("axis", axis));
            return;
        }
        TensorSpec input = inputs[0];
        int rank = input.Dimensions.Length;
        if (operation is AxisOperation stack)
        {
            long axis = stack.Axis < 0 ? stack.Axis + rank + 1 : stack.Axis;
            string dimension = Index([axis]);
            var inserted = new string[node.Input.Count];
            for (int i = 0; i < inserted.Length; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                inserted[i] = Emit("Unsqueeze", [node.Input[i], dimension], false);
            }
            Emit("Concat", inserted, true, Integer("axis", axis));
            return;
        }

        string value = node.Input[0];
        if (operation is QuarterTurn rotation)
        {
            var (first, second) = rotation.Axes(rank);
            if (rotation.Turns == 0)
            {
                Emit("Identity", [value], true);
                return;
            }
            long[] reversed = rotation.Turns switch { 1 => [second], 2 => [first, second], _ => [first] };
            value = Emit("Slice", [value, Repeat(long.MaxValue), Repeat(long.MinValue), Index(reversed),
                Repeat(-1)], !rotation.SwapsAxes);
            if (rotation.SwapsAxes)
            {
                long[] permutation = [.. Enumerable.Range(0, rank).Select(i => (long)i)];
                (permutation[first], permutation[second]) = (second, first);
                Emit("Transpose", [value], true, Vector("perm", permutation));
            }
            return;

            string Repeat(long scalar) => Index([.. Enumerable.Repeat(scalar, reversed.Length)]);
        }

        var layout = new RollLayout((TensorRoll)operation, input);
        if (layout.Moves.IsEmpty)
        {
            Emit("Identity", [value], true);
            return;
        }
        if (layout.Flatten) value = Emit("Reshape", [value, Index([-1])], false);
        for (int i = 0; i < layout.Moves.Length; ++i)
        {
            var (axis, size, displacement) = layout.Moves[i];
            string dimension = Index([axis]), split = Index([size - displacement]);
            string suffix = Emit("Slice", [value, split, Index([size]), dimension], false);
            string prefix = Emit("Slice", [value, Index([0]), split, dimension], false);
            value = Emit("Concat", [suffix, prefix], !layout.Flatten && i == layout.Moves.Length - 1,
                Integer("axis", axis));
        }
        if (layout.Flatten) Emit("Reshape", [value, Index(input.Dimensions.AsSpan())], true);

        string Coordinate(int source, int axis, int dimensions, string grid, bool final)
        {
            var shape = Enumerable.Repeat(1L, dimensions).ToArray();
            shape[axis] = -1;
            string line = Emit("Reshape", [node.Input[source], Index(shape)], false);
            return Emit("Expand", [line, grid], final);
        }

        string Index(ReadOnlySpan<long> numbers)
        {
            var constant = new TensorProto
            {
                Name = node.Name + "_index" + serial++, DataType = (int)ScalarType.Int64, Dims = { numbers.Length }
            };
            foreach (long number in numbers) constant.Int64Data.Add(number);
            graph.Initializer.Add(constant);
            return constant.Name;
        }

        string Emit(string operationName, string[] arguments, bool final, params AttributeProto[] attributes)
        {
            var id = final ? node.Output[0] : node.Name + "_part" + serial++;
            graph.Node.Add(new NodeProto
            {
                Name = final ? node.Name : id, OpType = operationName, Input = { arguments },
                Output = { id }, Attribute = { attributes }
            });
            return id;
        }
    }
}
