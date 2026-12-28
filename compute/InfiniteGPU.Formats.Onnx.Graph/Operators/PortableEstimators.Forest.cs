using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using global::Onnx;
using static InfiniteGPU.Formats.Onnx.OnnxExpression;
using Field = global::Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal sealed partial class PortableEstimators
{
    // Keep the expansion small enough to run as one tensor region. Larger ensembles
    // retain the provider's optimized traversal instead of evaluating every leaf.
    private const int NodeLimit = 127;
    private const int ScoreLimit = 32;
    private const int DepthLimit = 16;

    private readonly record struct Decision(int Column, string? Test, float Threshold,
        int WhenTrue, int WhenFalse, bool MissingTrue, float[]? Scores = null);

    private sealed record DecisionForest(Decision[] Nodes, int[] Roots, bool Average,
        float[]? Bias = null, AttributeProto? Labels = null)
    {
        internal bool IsTree(long columns)
        {
            var visited = new bool[Nodes.Length];
            foreach (int root in Roots)
                if (!Visit(root, 0) || Nodes[root].Scores != null) return false;
            return visited.All(static item => item);

            bool Visit(int current, int depth)
            {
                if ((uint)current >= (uint)Nodes.Length || depth > DepthLimit || visited[current]) return false;
                visited[current] = true;
                var branch = Nodes[current];
                if (branch.Scores != null) return true;
                return branch.Test != null && branch.Column >= 0 && branch.Column < columns &&
                    Visit(branch.WhenTrue, depth + 1) && Visit(branch.WhenFalse, depth + 1);
            }
        }
    }

    private bool Forest(long columns, CancellationToken token)
    {
        DecisionForest? forest = node.OpType == "TreeEnsemble" ? ReadForest() : ReadLegacyForest();
        if (forest == null || !forest.IsTree(columns)) return false;

        // A feature column and its NaN mask are reused throughout the ensemble.
        var gathered = new Dictionary<int, string>();
        var missing = new Dictionary<int, string>();
        string? sum = null;
        foreach (int root in forest.Roots)
        {
            var result = Lower(root);
            sum = sum == null ? result : graph.Call("Add", [sum, result]);
        }
        if (sum == null) return false;
        if (forest.Average && forest.Roots.Length > 1)
            sum = graph.Call("Div", [sum, Scalar(forest.Roots.Length)]);
        if (forest.Bias != null) sum = graph.Call("Add", [sum, Row(forest.Bias)]);
        string output = forest.Labels == null ? Y : node.Output[1];
        graph.Assign(output, "Identity", [sum]);
        if (forest.Labels != null) Predict(output, forest.Labels);
        return true;

        string Row(float[] data) => graph.Constant(new TensorProto
        {
            DataType = 1, Dims = { 1, data.Length }, FloatData = { data }
        });

        string Lower(int position)
        {
            token.ThrowIfCancellationRequested();
            var decision = forest.Nodes[position];
            if (decision.Scores != null) return Row(decision.Scores);
            if (!gathered.TryGetValue(decision.Column, out string? values))
            {
                values = graph.Call("Gather", [X, graph.Vector(decision.Column)], Integer("axis", 1));
                gathered.Add(decision.Column, values);
            }
            string condition = graph.Call(decision.Test!, [values, Scalar(decision.Threshold)]);
            if (decision.MissingTrue)
            {
                if (!missing.TryGetValue(decision.Column, out var mask))
                {
                    mask = graph.Call("IsNaN", [values]);
                    missing.Add(decision.Column, mask);
                }
                condition = graph.Call("Or", [condition, mask]);
            }
            return graph.Call("Where", [condition, Lower(decision.WhenTrue), Lower(decision.WhenFalse)]);
        }
    }

    private long[]? Integers(string field, int limit = NodeLimit) =>
        Get(field) is { Type: Field.Ints, Ints.Count: > 0 } a && a.Ints.Count <= limit
            ? a.Ints.ToArray() : null;

    private long[]? Directions(int length)
    {
        const string key = "nodes_missing_value_tracks_true";
        if (Get(key) == null) return new long[length];
        var values = Integers(key);
        return values?.Length == length && values.All(static n => n is 0 or 1) ? values : null;
    }

    private float[]? Numbers(string field, int length, bool typed = false)
    {
        var attr = Get(field);
        if (!typed && Get(field + "_as_tensor") is { } alternative)
        {
            if (attr != null) return null;
            typed = true;
            attr = alternative;
        }
        if (typed)
        {
            if (attr is not { Type: Field.Tensor, T: { DataType: 1, Dims: [var size], ExternalData.Count: 0,
                    DataLocation: TensorProto.Types.DataLocation.Default, Segment: null } tensor } || size != length) return null;
            _ = DenseTensorData.Inline(tensor);
            if (!tensor.RawData.IsEmpty)
            {
                var values = new float[length];
                for (int i = 0; i < length; ++i)
                    values[i] = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(tensor.RawData.Span[(i * 4)..]);
                return values.All(float.IsFinite) ? values : null;
            }
            return tensor.FloatData.All(float.IsFinite) ? tensor.FloatData.ToArray() : null;
        }
        return attr is { Type: Field.Floats } && attr.Floats.Count == length && attr.Floats.All(float.IsFinite)
            ? attr.Floats.ToArray() : null;
    }
}
