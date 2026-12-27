using System;
using System.Collections.Generic;
using System.Linq;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class ProjectionPlanner
{
    // Keep an operation if another output, branch or control-flow capture still needs
    // it. Walk semantic dependencies, including the implicit inputs of subgraphs.
    private ModelProto Substitute(HeadRewrite[] rewrites)
    {
        var source = graph.Model.Graph;
        var model = graph.CreateHeader();
        var target = model.Graph = graph.CreateGraph(0);
        target.Input.Add(source.Input);
        target.Output.Add(source.Output);
        target.ValueInfo.Add(source.ValueInfo);
        target.Initializer.Add(source.Initializer);
        target.SparseInitializer.Add(source.SparseInitializer);

        var needed = new bool[graph.ValueCount];
        var obsolete = new bool[graph.ValueCount];
        var retained = new bool[graph.Nodes.Length];
        var replacements = rewrites.ToDictionary(item => graph.Nodes[item.Product].SourceIndex);
        foreach (var output in graph.Results) needed[output.Id] = true;
        foreach (var item in rewrites)
        {
            target.Initializer.Add(item.Prefix.Initializer);
            target.Initializer.Add(item.Branches.Initializer);
            target.ValueInfo.Add(item.Branches.ValueInfo);
            foreach (var node in item.Prefix.Node.Concat(item.Branches.Node))
                foreach (string input in node.Input)
                    if (graph.TryResolve(input, out var value)) needed[value.Id] = true;
            foreach (var input in graph.Nodes[item.Product].Inputs) obsolete[input.Id] = true;
        }
        for (int i = graph.Nodes.Length - 1; i >= 0; i--)
        {
            token.ThrowIfCancellationRequested();
            var step = graph.Nodes[i];
            if (replacements.ContainsKey(step.SourceIndex)) continue;
            bool discard = step.Outputs.Any(t => obsolete[t.Id]) && step.Operator.Domain == "" &&
                step.Operator.Name is "Transpose" or "Reshape" or "Unsqueeze" or "Squeeze" or "Split"
                    or "Shape" or "Concat" or "Gather" or "Identity" or "Cast" or "Constant" or "Softmax"
                    or "MatMul" or "Mul" or "Div" or "Add" or "Sub" or "Where";
            if ((discard || step.IsWeightPreparation) && !step.Outputs.Any(t => needed[t.Id]))
            {
                foreach (var input in step.Inputs) obsolete[input.Id] = true;
                continue;
            }
            retained[step.SourceIndex] = true;
            foreach (var input in step.Inputs) needed[input.Id] = true;
        }
        for (int i = 0; i < source.Node.Count; i++)
        {
            if (replacements.TryGetValue(i, out var item))
            {
                target.Node.Add(item.Prefix.Node);
                target.Node.Add(item.Branches.Node);
            }
            else if (retained[i]) target.Node.Add(source.Node[i]);
        }
        return model;
    }
}
