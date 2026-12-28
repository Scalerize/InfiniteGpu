using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>
/// Convert one bounded, terminal Loop into a reusable interval. The local ONNX
/// iteration index is distinct from the original absolute index. The former
/// controls the interval, the latter remains visible to the original body.
/// </summary>
internal static class IterationGroups
{
    internal sealed record Program(OnnxGraph Graph, string[] StateInputs, int Cut);

    internal static Program? Lower(OnnxGraph source, IReadOnlyDictionary<string, TensorLayout> inputs,
        int groups, CancellationToken token)
    {
        if (groups < 2 || source.Nodes.Length == 0) return null;
        var graph = source.Model.Graph;
        // A normalized graph can retain dead sequence indices. Immutable
        // preparations with no consumer are scheduled after the final result.
        // Match the logical terminal rather than the physical array's tail.
        int terminal = source.Results[0].Producer;
        if (terminal < 0 || source.Results.Any(result => result.Producer != terminal)) return null;
        var last = source.Nodes[terminal];
        var loop = graph.Node[last.SourceIndex];
        if (loop.OpType != "Loop" || loop.Domain is not ("" or "ai.onnx") ||
            last.SourceIndex != graph.Node.Count - 1 || loop.Input.Count != loop.Output.Count + 2 ||
            loop.Output.Count is < 1 or > 1022 || loop.Output.Any(string.IsNullOrEmpty) ||
            source[loop.Input[0]] is not { Layout.Integers: [long trips], Producer: TensorEdge.Weight } ||
            trips < groups || trips > 4096) return null;

        var body = loop.Attribute.Single().G;
        if (body.Node.Any(IsStochastic)) return null;

        // Share every immutable protobuf message, including inline tensors and
        // pinned views. Only new counters and state links are constructed.
        var model = source.CreateHeader();
        var view = model.Graph = new GraphProto { Name = graph.Name };
        view.Input.Add(graph.Input);
        view.Initializer.Add(graph.Initializer);
        view.SparseInitializer.Add(graph.SparseInitializer);
        view.ValueInfo.Add(graph.ValueInfo.Where(v => !loop.Output.Contains(v.Name)));
        view.Node.Add(graph.Node.Take(graph.Node.Count - 1));
        var names = source.Values.Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
        names.UnionWith(body.Input.Select(v => v.Name));
        names.UnionWith(body.Initializer.Select(v => v.Name));
        names.UnionWith(body.Node.SelectMany(n => n.Output));
        int nameIndex = 0;
        string Fresh()
        {
            string name;
            do name = $"ig_iteration_{nameIndex++}";
            while (!names.Add(name));
            return name;
        }

        string Scalar(long value, int type = 7)
        {
            var constant = new TensorProto { Name = Fresh(), DataType = type };
            if (type == 7) constant.Int64Data.Add(value);
            else constant.Int32Data.Add((int)value);
            view.Initializer.Add(constant);
            return constant.Name;
        }

        string Seed(string name)
        {
            string value = Fresh();
            view.Node.Add(Op("Identity", [name], value));
            return value;
        }

        var states = loop.Input.Skip(2).Select(Seed).ToList();
        string start = Seed(Scalar(0));
        string active = Seed(loop.Input[1].Length > 0 ? loop.Input[1] : Scalar(1, 9));
        states.Add(start);
        states.Add(active);

        // A non-divisible trip count uses r windows of q+1, then groups-r
        // windows of q. Even the shortest window executes at least one step
        // unless the original stop condition has already become false.
        long q = trips / groups;
        long r = trips % groups;
        long upper = q + (r == 0 ? 0 : 1);
        string local = Fresh(), previous = Fresh(), next = Fresh(), condition = Fresh();
        var chunk = new GraphProto { Name = body.Name };
        chunk.Input.Add(Boundary(local, 7));
        chunk.Input.Add(body.Input.Skip(1));
        chunk.Input.Add(body.Input[0]);
        chunk.Input.Add(Boundary(previous, 9));
        chunk.Initializer.Add(body.Initializer);
        chunk.SparseInitializer.Add(body.SparseInitializer);
        chunk.ValueInfo.Add(body.ValueInfo);
        chunk.Node.Add(body.Node);
        chunk.Node.Add(Op("Add", [body.Input[0].Name, Scalar(1)], next));
        chunk.Node.Add(Op("Identity", [body.Output[0].Name], condition));
        if (r == 0)
            chunk.Output.Add(body.Output[0]);
        else
        {
            string early = Fresh(), beforeLast = Fresh(), open = Fresh(), keep = Fresh();
            chunk.Node.Add(Op("Less", [body.Input[0].Name, Scalar(r * upper)], early));
            chunk.Node.Add(Op("Less", [local, Scalar(q - 1)], beforeLast));
            chunk.Node.Add(Op("Or", [early, beforeLast], open));
            chunk.Node.Add(Op("And", [body.Output[0].Name, open], keep));
            chunk.Output.Add(Boundary(keep, 9));
        }
        chunk.Output.Add(body.Output.Skip(1));
        chunk.Output.Add(Boundary(next, 7));
        chunk.Output.Add(Boundary(condition, 9));

        string offset = Fresh(), keepGoing = Fresh();
        var repeat = new NodeProto
        {
            Name = loop.Name, Domain = loop.Domain, OpType = "Loop",
            Input = { Scalar(upper), active, states },
            Output = { loop.Output, offset, keepGoing },
            Attribute = { new AttributeProto { Name = "body", Type = AttributeProto.Types.AttributeType.Graph, G = chunk } }
        };
        view.Node.Add(repeat);
        foreach (var name in loop.Output) view.Output.Add(source[name].Declaration);
        view.Output.Add(Boundary(offset, 7));
        view.Output.Add(Boundary(keepGoing, 9));

        var plan = new OnnxGraph(model, inputs, OnnxWeights.ForRewrite(source), token,
            originalModel: source.OriginalModel, schemas: source.Schemas, shapes: source.Shapes,
            mutableOutputs: states.ToHashSet(StringComparer.Ordinal), target: source.Target);
        int cut = states.Max(name => plan[name].Producer) + 1;
        if (cut < 1 || cut >= plan.Nodes.Length || !plan.CanCut[cut]) return null;
        return new(plan, states.ToArray(), cut);
    }

    private static bool IsStochastic(NodeProto node) =>
        node.Domain is not ("" or "ai.onnx") || node.OpType.StartsWith("Random", StringComparison.Ordinal) ||
        node.OpType is "Dropout" or "Bernoulli" or "Multinomial" ||
        node.Attribute.Any(a => a.G != null && a.G.Node.Any(IsStochastic));

    private static NodeProto Op(string kind, string[] inputs, string output) =>
        new() { OpType = kind, Input = { inputs }, Output = { output } };
    private static ValueInfoProto Boundary(string name, int type) => new TensorLayout(type, []).AsBoundary(name);
}
