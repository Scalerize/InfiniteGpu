using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Re-emit a complete dense region through the common compiler while keeping the worker's
/// public names, initializer bytes and order of results. Unrepresentable graphs retain their native path.
/// A model for a value-dependent operation is usable only after checking the matching
/// RegionBinding against each incoming frame, including hits in the shape cache.</summary>
internal static class RegionExecutable
{
    internal static ModelProto? Build(OnnxGraph source, RegionBinding binding, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var program = binding.Program;
        if (program.Outputs.Length != source.Results.Length ||
            binding.Inputs.Length != program.InputCount ||
            source.Model.Graph.Input.Any(port => source[port.Name].Producer != TensorEdge.GraphInput))
            return null;

        var model = RegionModel.Build(program, token);
        var graph = model.Graph;
        if (graph.Node.Count > OnnxEnvelope.MaxNodes) return null;
        var names = new GraphNames(source.Model.Graph, token);
        var assigned = new Dictionary<string, string>(StringComparer.Ordinal);
        // Keep all names in the original namespace distinct from generated helper values.
        for (int i = 0; i < binding.Inputs.Length; ++i)
            assigned.Add(RegionModel.Name(i), binding.Inputs[i].Name);
        if (binding.Projections.Length != program.Steps.Length) return null;
        for (int i = 0; i < binding.Projections.Length; ++i)
            assigned.Add(RegionModel.Name(program.InputCount + i), binding.Projections[i].Name);

        string NameOf(string id)
        {
            if (id.Length == 0) return "";
            if (!assigned.TryGetValue(id, out string? name))
                assigned.Add(id, name = names.Fresh("region"));
            return name;
        }

        foreach (var initializer in graph.Initializer) initializer.Name = NameOf(initializer.Name);
        var inputs = graph.Input.ToArray();
        graph.Input.Clear();
        for (int i = 0; i < inputs.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            var value = binding.Inputs[i];
            if (value.Producer == TensorEdge.Weight)
            {
                if (value.Dense is not { ExternalData.Count: 0, Segment: null } weight ||
                    weight.Name != value.Name || weight.DataLocation == TensorProto.Types.DataLocation.External)
                    return null;
                graph.Initializer.Add(weight);
            }
            else
            {
                inputs[i].Name = value.Name;
                graph.Input.Add(inputs[i]);
            }
        }
        foreach (var result in graph.Output) result.Name = NameOf(result.Name);
        foreach (var info in graph.ValueInfo) info.Name = NameOf(info.Name);
        foreach (var node in graph.Node)
        {
            token.ThrowIfCancellationRequested();
            // The producer of a lexical capture belongs to the enclosing graph.
            // A plain rename would be incorrect inside an unbound branch.
            if (node.Attribute.Any(a => a.G != null || a.Graphs.Count != 0)) return null;
            for (int i = 0; i < node.Input.Count; ++i) node.Input[i] = NameOf(node.Input[i]);
            for (int i = 0; i < node.Output.Count; ++i) node.Output[i] = NameOf(node.Output[i]);
        }
        return model;
    }
}
