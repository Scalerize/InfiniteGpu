using System;
using System.Linq;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>
/// A batch may stop when every row is finished, even if separate shards finish on
/// different iterations. Prove that running an already finished row for longer would
/// leave each observable state unchanged. Never make a general reduction row-local.
/// </summary>
internal static class StableStop
{
    internal static int Find(OnnxGraph outer, NodeProto loop, BoundedIteration.Frame frame)
    {
        if (frame.States == 0 || frame.States != loop.Output.Count) return -1;
        var body = frame.Program;
        var graph = body.Model.Graph;
        string Before(int slot) => graph.Input[slot + 2].Name;
        string After(int slot) => body.Results[slot + 1].Name;
        var gate = Producing(body, body.Results[0].Name, "Equal", 2);
        if (gate == null || !MatchConstant(body, gate.Input[1], 0)) return -1;
        var minimum = Producing(body, gate.Input[0], "ReduceMin", 1);
        if (minimum == null || body[gate.Input[0]].PublicOutput ||
            body[gate.Input[0]].Layout.Dimensions.Length != 0 ||
            body[minimum.Input[0]].Layout is not { ElementType: 6 or 7, Dimensions.Length: 1 })
            return -1;
        var cast = Producing(body, minimum.Input[0], "Cast", 1);
        if (cast == null) return -1;
        var combine = Producing(body, cast.Input[0], "Or", 2) ??
            Producing(body, cast.Input[0], "Identity", 1);
        if (combine == null) return -1;
        int terminal = -1;
        for (int i = 0; i < frame.States; ++i)
            if (After(i) == cast.Input[0] && combine.Input.Contains(Before(i))) terminal = i;
        if (terminal == -1) return -1;

        // The global stop flag cannot reach any carried data or a nested capture.
        foreach (var op in body.Nodes)
            if (op.Inputs.Contains(body.Results[0]) ||
                op.Inputs.Contains(body[gate.Input[0]]) && !ReferenceEquals(graph.Node[op.SourceIndex], gate))
                return -1;

        string done = Before(terminal);
        for (int i = 0; i < frame.States; ++i)
        {
            if (i == terminal) continue;
            var prior = Before(i);
            var next = After(i);
            if (next == prior || Producing(body, next, "Identity", 1)?.Input[0] == prior) continue;
            if (IsCount(body, prior, next, done)) continue;
            var choose = Producing(body, next, "Where", 3);
            if (choose == null) return -1;
            if (choose.Input[0] == done && choose.Input[1] == prior) continue;
            if (choose.Input[2] != prior || !IsHistory(i, choose)) return -1;
        }
        return body.Nodes[body[minimum.Output[0]].Producer].SourceIndex;

        bool IsHistory(int slot, NodeProto write)
        {
            // Each column is visited at most once, at its own absolute index.
            // Done rows write the pad token, which is already present in all
            // untouched columns of the original integer history buffer.
            var mask = Producing(body, write.Input[0], "Equal", 2);
            if (mask == null || mask.Input[1] != graph.Input[0].Name ||
                body[Before(slot)].Layout is not { ElementType: 7, Dimensions: [_, var width] } ||
                width is < 1 or > TensorLayout.MaxRank ||
                Literal(body, mask.Input[0]) is not { Dims.Count: 1 } columns ||
                columns.Dims[0] != width || OnnxWeights.Inline(columns).Integers is not { } offsets)
                return false;
            for (int i = 0; i < offsets.Length; ++i)
                if (offsets[i] != i) return false;
            var column = Producing(body, write.Input[1], "Unsqueeze", 2);
            if (column == null || body[write.Input[1]].Layout.Dimensions is not [_, 1]) return false;
            var token = Producing(body, column.Input[0], "Where", 3);
            if (token == null || token.Input[0] != done ||
                Literal(body, token.Input[1]) is not { Dims.Count: 0 } fill ||
                OnnxWeights.Inline(fill).Integers is not [long padding]) return false;
            var add = Producing(outer, loop.Input[slot + 2], "Add", 2);
            if (add == null || Literal(outer, add.Input[1]) is not { DataType: 7 } initial ||
                initial.Dims is not [1, _] || initial.Dims[1] != width) return false;
            var zero = Producing(outer, add.Input[0], "Unsqueeze", 2);
            if (zero == null || outer[zero.Input[0]].Layout.ElementType != 7) return false;
            // Integer prompts use x - x. Floating encoders expand an exact
            // integer zero to the row count instead of reading private samples.
            var cancel = Producing(outer, zero.Input[0], "Sub", 2);
            if (cancel == null)
            {
                var broadcast = Producing(outer, zero.Input[0], "Expand", 2);
                if (broadcast == null || !MatchConstant(outer, broadcast.Input[0], 0)) return false;
            }
            else if (cancel.Input[0] != cancel.Input[1]) return false;
            var vector = new TensorProto { DataType = 7, Dims = { width }, RawData = initial.RawData };
            vector.Int64Data.Add(initial.Int64Data);
            return OnnxWeights.Inline(vector).Integers?.All(t => t == padding) == true;
        }

        bool MatchConstant(OnnxGraph source, string name, long value) =>
            Literal(source, name) is { Dims.Count: 0 } scalar &&
            OnnxWeights.Inline(scalar).Integers is [long current] && current == value;

        TensorProto? Literal(OnnxGraph source, string name)
        {
            var edge = source[name];
            if (ReferenceEquals(source, body) && edge.Producer == TensorEdge.GraphInput &&
                graph.Input.Skip(loop.Input.Count).Any(input => input.Name == name))
                edge = outer[name];
            return edge.Dense is { DataLocation: TensorProto.Types.DataLocation.Default, ExternalData.Count: 0 }
                ? edge.Dense : null;
        }
    }

    private static bool IsCount(OnnxGraph body, string prior, string next, string done)
    {
        var add = Producing(body, next, "Add", 2);
        if (add == null || add.Input[0] != prior || body[prior].Layout.ElementType is not (6 or 7)) return false;
        var cast = Producing(body, add.Input[1], "Cast", 1);
        return cast != null && Producing(body, cast.Input[0], "Not", 1)?.Input[0] == done;
    }

    private static NodeProto? Producing(OnnxGraph graph, string name, string kind, int arity)
    {
        if (name.Length == 0 || !graph.TryResolve(name, out var edge) || edge.Producer < 0) return null;
        var op = graph.Model.Graph.Node[graph.Nodes[edge.Producer].SourceIndex];
        return op.Domain is "" or "ai.onnx" && op.OpType == kind && op.Input.Count == arity &&
            op.Input.All(i => i.Length > 0) && op.Output.Count == 1 ? op : null;
    }
}
