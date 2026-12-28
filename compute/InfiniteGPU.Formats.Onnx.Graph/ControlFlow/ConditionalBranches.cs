using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>
/// Keep each If operator atomic. Its branch graphs see outer values by name,
/// including values absent from the If node's explicit condition input.
/// </summary>
internal static class ConditionalBranches
{
    private const int MaxDepth = 8;

    public static (TensorLayout[] Outputs, long Bytes) Analyze(OnnxGraph outer, NodeProto op,
        List<TensorEdge> dependencies, int depth, CancellationToken token)
    {
        if (depth >= MaxDepth || op.Domain is not ("" or "ai.onnx") || op.OpType != "If" ||
            op.Input.Count != 1 || dependencies.Count != 1 || dependencies[0].Layout.ElementType != 9 ||
            TensorLayout.Elements(dependencies[0].Layout.Dimensions) != 1 || op.Attribute.Count != 2)
            throw Unsupported();

        var predicate = dependencies[0].Layout.Integers;
        var thenBranch = AnalyzeBody("then_branch", predicate is [0]);
        var elseBranch = AnalyzeBody("else_branch", predicate is [1]);
        for (int i = 0; i < op.Output.Count; i++)
        {
            var left = thenBranch.Outputs[i];
            var right = elseBranch.Outputs[i];
            if (left.ElementType != right.ElementType) throw Unsupported();
            if (!left.Dimensions.AsSpan().SequenceEqual(right.Dimensions))
            {
                // In expanded functions both subgraph output types can be omitted.
                // Preserve both budgets. Select a layout only for a proven condition,
                // re-evaluated with all shape operands at every worker admission.
                if (predicate is not [0 or 1] || op.Attribute.Any(a => a.G.Output[i].Type != null))
                    throw Unsupported();
                thenBranch.Outputs[i] = predicate[0] == 1 ? left : right;
                continue;
            }
            if (left.HasVariableSize || right.HasVariableSize)
            {
                var minimum = new long[left.Dimensions.Length];
                for (int axis = 0; axis < minimum.Length; axis++)
                    minimum[axis] = Math.Min(left.LowerDimensions[axis], right.LowerDimensions[axis]);
                thenBranch.Outputs[i] = left.WithMinimum(minimum);
                continue;
            }
            if (!ReferenceEquals(left.Counter, right.Counter))
                thenBranch.Outputs[i] = left = left with { Counter = null };
            // The chosen branch may differ between requests. A shape value is only
            // statically known if both branches produce exactly the same integers.
            if (left.Integers is not null && (right.Integers is null || !left.Integers.AsSpan().SequenceEqual(right.Integers)))
                thenBranch.Outputs[i] = left with { Integers = null };
            if (left.Reals is not null && (right.Reals is null || !left.Reals.AsSpan().SequenceEqual(right.Reals)))
                thenBranch.Outputs[i] = thenBranch.Outputs[i] with { Reals = null };
        }
        // Both sets of constants can remain resident. Count both inner peaks to
        // overestimate rather than under-admit an untested branch.
        return (thenBranch.Outputs, checked(thenBranch.Bytes + elseBranch.Bytes));

        (TensorLayout[] Outputs, long Bytes) AnalyzeBody(string key, bool inactive)
        {
            var attr = op.Attribute.FirstOrDefault(a => a.Name == key);
            if (attr is not { Type: AttributeProto.Types.AttributeType.Graph, G: { } source } ||
                source.Input.Count != 0 || source.Output.Count != op.Output.Count || source.Node.Count == 0)
                throw Unsupported();

            var analysis = InspectCore(outer, source, depth, token, inactive);
            var known = new HashSet<int>(dependencies.Select(edge => edge.Id));
            long capturedBytes = 0;
            foreach (var input in analysis.Model.Graph.Input)
            {
                if (!outer.TryResolve(input.Name, out var capture)) throw Unsupported();
                if (known.Add(capture.Id)) dependencies.Add(capture);
                capturedBytes = checked(capturedBytes + capture.Layout.ByteCount);
            }
            var cost = new StageWindow(analysis);
            cost.Measure(0, analysis.Nodes.Length);
            cost.IncludeOriginalFeeds();
            return (analysis.Results.Select(edge => edge.Layout).ToArray(), checked(cost.RuntimePeak - capturedBytes));
        }
    }

    internal static OnnxGraph Inspect(OnnxGraph outer, GraphProto source, int depth, CancellationToken token) =>
        InspectCore(outer, source, depth, token, false);

    private static OnnxGraph InspectCore(OnnxGraph outer, GraphProto source, int depth, CancellationToken token, bool inactive)
    {
        if (depth >= MaxDepth || source.Input.Count != 0 || source.Node.Count == 0) throw Unsupported();
        var header = outer.CreateHeader();
        var view = header.Graph = new GraphProto { Name = source.Name };
        view.Initializer.Add(source.Initializer);
        view.SparseInitializer.Add(source.SparseInitializer);
        view.Node.Add(source.Node);
        // A shape guard may constrain a dimension to 1 only inside the true branch.
        // Recompute the inactive branch with the current feeds to budget both paths.
        // Keep the rank and element type, and still require identical inferred outputs.
        foreach (var output in source.Output) view.Output.Add(inactive ? WithoutExtents(output) : output);
        foreach (var value in source.ValueInfo) view.ValueInfo.Add(inactive ? WithoutExtents(value) : value);

        var bindings = new Dictionary<string, TensorLayout>(StringComparer.Ordinal);
        foreach (var name in Captures(source, depth + 1, token).Order(StringComparer.Ordinal))
        {
            if (!outer.TryResolve(name, out var capture))
                throw new InvalidOperationException("A conditional branch refers to an unknown outer value.");
            bindings.Add(name, capture.Layout);
            view.Input.Add(capture.Declaration);
        }
        return new OnnxGraph(header, bindings, new OnnxWeights(null), token, depth + 1,
            schemas: outer.Schemas, iterations: outer.Iterations, shapes: outer.Shapes, target: outer.Target);
    }

    private static ValueInfoProto WithoutExtents(ValueInfoProto value)
    {
        if (value.Type?.TensorType?.Shape is not { } shape || shape.Dim.Count == 0) return value;
        if (shape.Dim.Count > TensorLayout.MaxRank) throw Unsupported();
        return new TensorLayout(value.Type.TensorType.ElemType, new long[shape.Dim.Count]).AsBoundary(value.Name);
    }

    internal static HashSet<string> Captures(GraphProto body, int depth, CancellationToken token)
    {
        if (depth > MaxDepth) throw Unsupported();
        var local = new HashSet<string>(body.Input.Select(i => i.Name), StringComparer.Ordinal);
        local.UnionWith(body.Initializer.Select(t => t.Name));
        local.UnionWith(body.SparseInitializer.Select(t => t.Values.Name));
        var needed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in body.Node)
        {
            token.ThrowIfCancellationRequested();
            local.UnionWith(node.Output);
            needed.UnionWith(node.Input);
            foreach (var attribute in node.Attribute)
            {
                if (attribute.Graphs.Count != 0) throw Unsupported();
                if (attribute.G is not null) needed.UnionWith(Captures(attribute.G, depth + 1, token));
            }
        }
        if (body.Output.Any(output => !local.Contains(output.Name)))
            throw new InvalidOperationException("A branch must define its own outputs.");
        needed.Remove(string.Empty);
        needed.ExceptWith(local);
        return needed;
    }

    private static NotSupportedException Unsupported() =>
        new("Only bounded ONNX If branches with matching output ranks, shapes and dtypes can be partitioned.");
}
