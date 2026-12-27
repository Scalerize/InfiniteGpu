using System;
using System.Linq;
using System.Threading;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class MicroBatches
{
    // Shape propagation can intentionally discard a length when a producer
    // returns a known value. A control predicate still has to be proved free
    // of dependencies on the original rows, even across a graph boundary.
    private static bool[]? Dependencies(OnnxGraph graph) =>
        graph.Model.Graph.Node.Any(n => n.OpType is "If" or "Loop" or "Scan")
            ? new bool[graph.ValueCount] : null;

    private static void TraceBranches(OnnxGraph outer, NodeProto node, Flow[] outerFlow, bool[] dependencies,
        long rows, int depth, CancellationToken token)
    {
        var condition = outer[node.Input[0]];
        if (dependencies[condition.Id] || outerFlow[condition.Id] != default) throw Unsupported();
        Flow[]? common = null;
        foreach (var attribute in node.Attribute)
        {
            if (attribute.G == null) throw Unsupported();
            var body = ConditionalBranches.Inspect(outer, attribute.G, depth, token);
            var flow = new Flow[body.ValueCount];
            var nested = Dependencies(body);
            foreach (var input in body.Model.Graph.Input)
            {
                int source = outer[input.Name].Id, target = body[input.Name].Id;
                flow[target] = outerFlow[source];
                if (nested != null) nested[target] = dependencies[source];
            }
            Trace(body, flow, rows, false, depth + 1, token, dependencies: nested);
            if (body.Results.Length != node.Output.Count) throw Unsupported();
            bool compare = common != null;
            common ??= new Flow[node.Output.Count];
            for (int i = 0; i < common.Length; ++i)
            {
                var value = flow[body.Results[i].Id];
                if (value.Kind is not (Kind.Data or Kind.Independent) || value.BatchPower != 0 ||
                    compare && common[i] != value) throw Unsupported();
                common[i] = value;
            }
        }
        if (common == null || node.Attribute.Count != 2) throw Unsupported();
        for (int i = 0; i < common.Length; ++i)
        {
            if (node.Output[i].Length == 0) throw Unsupported();
            var result = outer[node.Output[i]];
            CheckAxis(result, common[i], rows);
            outerFlow[result.Id] = common[i];
        }
    }
}
