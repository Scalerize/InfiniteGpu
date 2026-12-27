using System;
using System.Collections.Generic;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class ProjectionPlanner
{
    // One writer for both explicit products and native attention kernels. Storage
    // bands belong to their worker. Live operands are sliced once in the prefix.
    private sealed class HeadFragments(ProjectionPlanner planner, OnnxGraph graph, AttentionRegions regions,
        OnnxWeights weights, string domain)
    {
        private readonly Dictionary<(string, int, int, int), string> _slices = [];
        private readonly HashSet<string> _declared = new(StringComparer.Ordinal);
        internal GraphProto Prefix { get; } = new();
        internal GraphProto Branches { get; } = new();

        internal string Finish(int first)
        {
            for (int i = first; i + 1 < Branches.Node.Count; i++)
                planner._localOperations.Add(Branches.Node[i].Output[0]);
            return Branches.Node[^1].Output[0];
        }

        internal string Project(HeadColumns projection, int start, int count)
        {
            int from = checked(projection.Offset + start * projection.Size);
            int length = checked(count * projection.Size);
            string value = planner.Emit(projection.Projection, from, length, Branches, weights);
            foreach (var correction in projection.Corrections)
                value = Apply(correction, value, input => CorrectionFor(input, from, length));
            if (projection.Order.Length == 0) return value;
            value = Reshape(value, 0, 0, count, projection.Size);
            var transpose = new NodeProto { Domain = domain, OpType = "Transpose",
                Input = { value }, Output = { planner.Next() } };
            transpose.Attribute.Add(new AttributeProto { Name = "perm", Type = AttributeProto.Types.AttributeType.Ints,
                Ints = { projection.Order } });
            Branches.Node.Add(transpose);
            value = transpose.Output[0];
            foreach (var correction in projection.PerHead)
                value = Apply(correction, value, name => Head(name, start, count));
            return value;
        }

        internal string Head(string name, int start, int count) =>
            Select(name, graph[name].Layout.Dimensions.Length - 3, start, count);

        // ORT infers zero context and QK extents from anonymous feature widths
        // and key lengths. Preserve source time symbols shared with an unsliced
        // mask across head partitions. Never freeze a sampled length or batch.
        internal void DescribeOperand(string name, string output, int targetRank, int heads, int width)
        {
            if (graph.TryResolve(output, out _) || !_declared.Add(output)) return;
            var source = graph[name];
            var dimensions = source.Layout.Dimensions;
            int axis = dimensions.Length == 5 ? 1 : dimensions.Length - 2;
            var declaration = new TensorLayout(source.Layout.ElementType, new long[targetRank]).AsBoundary(output);
            var shape = declaration.Type.TensorType.Shape.Dim;
            var time = source.Annotation?.Type?.TensorType?.Shape?.Dim[axis];
            if (source.Dense != null || time?.HasDimValue == true) shape[targetRank - 2].DimValue = dimensions[axis];
            else if (time?.HasDimParam == true) shape[targetRank - 2].DimParam = time.DimParam;
            if (targetRank == 4) shape[1].DimValue = heads;
            shape[^1].DimValue = targetRank == 4 ? width : checked((long)heads * width);
            Branches.ValueInfo.Add(declaration);
        }

        // Zeros retain the dynamic leading dimensions, even for the last short microbatch.
        internal string Reshape(string value, params long[] shape) => Shape("Reshape", value, shape);

        internal string Shape(string operation, string value, params long[] pattern)
        {
            var vector = new TensorProto { Name = planner.Next(), DataType = 7, Dims = { pattern.Length },
                Int64Data = { pattern } };
            Branches.Initializer.Add(vector);
            var node = new NodeProto { Domain = domain, OpType = operation,
                Input = { value, vector.Name }, Output = { planner.Next() } };
            Branches.Node.Add(node);
            return node.Output[0];
        }

        private string Apply(Correction correction, string input, Func<string, string> counterpart)
        {
            var step = Copy(correction.Operation, planner.Next());
            int slot = correction.LocalSlot;
            step.Input[slot] = input;
            if (step.Input.Count == 2) step.Input[1 - slot] = counterpart(step.Input[1 - slot]);
            Branches.Node.Add(step);
            return step.Output[0];
        }

        // A low-rank correction A @ B only needs the columns of B owned by this
        // head group. Share A's compact result and retain the original scale.
        private string CorrectionFor(string name, int offset, int width)
        {
            long[] shape = graph[name].Layout.Dimensions;
            var node = regions.PrivateSource(name);
            int slot = 0;
            NodeProto? factor = null;
            if (node is { OpType: "Mul", Input.Count: 2 })
            {
                slot = regions.PrivateSource(node.Input[0])?.OpType == "MatMul" ? 0 : 1;
                factor = node;
                node = regions.PrivateSource(factor.Input[slot]);
            }
            if (shape.Length != 3 || node is not { OpType: "MatMul", Input.Count: 2 } ||
                !shape.AsSpan().SequenceEqual(graph[node.Output[0]].Layout.Dimensions) ||
                shape[2] == 1 || planner.StaticColumns(node) is not { } projection)
                return Select(name, shape.Length - 1, offset, width);
            var part = planner.Emit(projection, offset, width, Branches, weights);
            if (factor == null) return part;
            return Apply(new(factor, slot), part, value =>
                Select(value, graph[value].Layout.Dimensions.Length - 1, offset, width));
        }

        // A variable operand is sliced before the fan-out. A materialized static weight
        // is cut in storage, so no worker downloads the complete tensor to select its heads.
        internal string Select(string name, int axis, int offset, int width)
        {
            var edge = graph[name];
            if (axis < 0 || edge.Layout.Dimensions[axis] == 1 || offset == 0 && width == edge.Layout.Dimensions[axis])
            {
                // Exporters often use a Constant node for the Softmax scale. A shared
                // preparation would otherwise be owned by rank 0 and serialize the rest.
                if (edge.Producer < 0 || !graph.Nodes[edge.Producer].IsWeightPreparation) return name;
                var producer = regions.Node(edge.Producer);
                if (producer.OpType != "Constant") return name;
                // Copy retains immutable attribute payloads by reference during planning.
                var copy = Copy(producer, planner.Next());
                Branches.Node.Add(copy);
                return copy.Output[0];
            }
            var key = (name, axis, offset, width);
            if (_slices.TryGetValue(key, out string? fragment)) return fragment;
            if (edge.Bytes > 0 && regions.StoredValue(edge) is { } tensor)
            {
                fragment = planner.Next();
                Prefix.Initializer.Add(weights.Band(graph.Weights, tensor, fragment, axis, offset, width));
            }
            else fragment = planner.Slice(Prefix, domain, name, axis, offset, width);
            _slices.Add(key, fragment);
            return fragment;
        }
    }
}
