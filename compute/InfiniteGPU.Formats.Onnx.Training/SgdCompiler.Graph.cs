using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Training;

internal static partial class SgdCompiler
{
    private static string Prepare(GraphProto graph, CaptureManifest capture, Parameter[] parameters, CancellationToken ct)
    {
        var names = new GraphNames(graph, ct);
        if (!names.TryReserve(Reset)) throw Invalid();
        var outputs = new Dictionary<string, NodeProto>(StringComparer.Ordinal);
        var available = graph.Input.Select(i => i.Name).ToHashSet(StringComparer.Ordinal);
        available.UnionWith(graph.Initializer.Select(t => t.Name));
        foreach (var node in graph.Node)
        {
            ct.ThrowIfCancellationRequested();
            if (node.Domain != "" || node.OpType is "Loop" or "Scan" or "Dropout" or "BatchNormalization"
                or "Multinomial" or "Bernoulli" || node.OpType.StartsWith("Random", StringComparison.Ordinal) ||
                node.Attribute.Any(a => a.G != null || a.Graphs.Count != 0) ||
                node.Input.Any(i => i.Length != 0 && !available.Contains(i))) throw Invalid();
            foreach (string output in node.Output)
                if (output.Length != 0 && (!available.Add(output) || !outputs.TryAdd(output, node))) throw Invalid();
        }

        var loss = capture.Outputs.Single(p => p.Role == "loss");
        if (loss.Dtype is not ("float32" or "float64") || loss.Shape.Length != 0) throw Invalid();
        string scalar = Mean(graph, outputs, names, loss.Name);
        var needed = new HashSet<string>(StringComparer.Ordinal) { scalar };
        foreach (var p in parameters)
        {
            if (!names.TryReserve(p.Gradient) || !names.TryReserve(p.Buffer) || !names.TryReserve(p.Flag) ||
                !available.Contains(p.Binding.Gradient)) throw Invalid();
            graph.Node.Add(new NodeProto
            {
                OpType = "Identity", Input = { p.Binding.Gradient }, Output = { p.Gradient }
            });
            needed.Add(p.Gradient);
        }

        // Keep only ancestors of the loss and parameter gradients. Auxiliary predictions and
        // gradients of user inputs remain available in the separately persisted portable graph.
        var kept = new List<NodeProto>(graph.Node.Count);
        for (int i = graph.Node.Count - 1; i >= 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            var node = graph.Node[i];
            if (!node.Output.Any(needed.Contains)) continue;
            kept.Add(node);
            foreach (string input in node.Input)
                if (input.Length != 0) needed.Add(input);
        }
        kept.Reverse();
        var trained = parameters.Select(p => p.Tensor.Name).ToHashSet(StringComparer.Ordinal);
        if (graph.Input.Any(i => !needed.Contains(i.Name))) throw Invalid();
        var constants = graph.Initializer.Where(t => needed.Contains(t.Name) && !trained.Contains(t.Name)).ToArray();
        var inputs = graph.Input.Where(i => !trained.Contains(i.Name)).ToArray();
        var data = graph.Input.ToDictionary(p => p.Name, StringComparer.Ordinal);
        graph.Node.Clear();
        graph.Node.Add(kept);
        graph.Initializer.Clear();
        graph.Initializer.Add(constants);
        graph.Input.Clear();
        graph.Input.Add(inputs);
        graph.Input.Add(parameters.Select(p => data[p.Tensor.Name]));
        graph.ValueInfo.Clear();
        graph.Output.Clear();
        graph.Output.Add(Tensor(scalar, ValueShape.Parse(loss.Dtype), []));
        return scalar;
    }

    private static string Mean(GraphProto graph, Dictionary<string, NodeProto> outputs, GraphNames names, string value)
    {
        while (outputs.TryGetValue(value, out var producer) && producer.Output[0] == value)
        {
            if (producer.OpType is "Identity" or "Squeeze" or "Reshape" && producer.Input.Count > 0)
            {
                value = producer.Input[0];
                continue;
            }
            if (!TrainingMeanLoss.Accepts(producer.Domain, producer.OpType, producer.Input.Count,
                producer.Attribute.Select(a => (a.Name, a.I, a.S.Memory)))) throw Invalid();
            if (producer.OpType != "ReduceMean" || producer.Attribute.Any(a => a.Name == "keepdims" && a.I == 0))
                return value;
            // Do not change the rank of the forward reduction used by the derivative.
            string scalar = names.NewNode("loss");
            graph.Node.Add(new NodeProto
            {
                OpType = "ReduceMean", Input = { producer.Input[0] }, Output = { scalar },
                Attribute = { new AttributeProto { Name = "keepdims", Type = AttributeProto.Types.AttributeType.Int, I = 0 } }
            });
            return scalar;
        }
        throw Invalid();
    }

    private static void Detach(ModelProto model, CaptureManifest capture, FrozenTraining frozen, string first,
        CancellationToken ct)
    {
        var graph = model.Graph;
        if (capture.Source.Revision == null || graph.Input.Count + frozen.Ports.Length + frozen.Parameters.Length + 1 >
            FrozenWeightPorts.MaxInputs || model.MetadataProps.Count != 0) throw Invalid();
        var names = new GraphNames(graph, ct);
        var declared = capture.ExternalWeights!.ToDictionary(w => w.Name, StringComparer.Ordinal);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var inputs = new List<ValueInfoProto>(frozen.Ports.Length);
        foreach (var port in frozen.Ports)
        {
            if (!names.TryReserve(port.Name) || !aliases.TryAdd(port.Weight, port.Name) ||
                !declared.TryGetValue(port.Weight, out var weight)) throw Invalid();
            inputs.Add(Tensor(port.Name, ValueShape.Parse(weight.Dtype), weight.Shape));
        }

        var constants = new List<TensorProto>(graph.Initializer.Count);
        foreach (var tensor in graph.Initializer)
        {
            ct.ThrowIfCancellationRequested();
            if (tensor.DataLocation != TensorProto.Types.DataLocation.External && tensor.ExternalData.Count == 0)
            {
                constants.Add(tensor);
                continue;
            }
            var part = OnnxExternalTensor.Read(tensor, true);
            if (!declared.Remove(part.Name, out var storage) || part.Location != storage.File ||
                part.Offset != storage.Offset || part.Bytes != storage.Bytes || part.Length != part.Bytes ||
                part.Type != (int)ValueShape.Parse(storage.Dtype) || !part.Dimensions.AsSpan().SequenceEqual(storage.Shape))
                throw Invalid();
        }
        if (declared.Count != 0 || graph.Input.Any(p => aliases.ContainsKey(p.Name))) throw Invalid();
        foreach (var node in graph.Node)
            for (int i = 0; i < node.Input.Count; i++)
                if (aliases.TryGetValue(node.Input[i], out string? alias)) node.Input[i] = alias;
        graph.Initializer.Clear();
        graph.Initializer.Add(constants);
        var publicInputs = graph.Input.ToArray();
        int at = Array.FindIndex(publicInputs, p => p.Name == first);
        if (at < 0) throw Invalid();
        graph.Input.Clear();
        graph.Input.Add(publicInputs.Take(at));
        graph.Input.Add(inputs);
        graph.Input.Add(publicInputs.Skip(at));
        model.MetadataProps.Add(new StringStringEntryProto { Key = FrozenWeightPorts.SourceKey, Value = capture.Source.Sha256 });
        model.MetadataProps.Add(new StringStringEntryProto { Key = FrozenWeightPorts.RevisionKey, Value = capture.Source.Revision });
        model.MetadataProps.Add(new StringStringEntryProto { Key = FrozenWeightPorts.TrainableKey, Value = frozen.TrainableSha256 });
    }
}
