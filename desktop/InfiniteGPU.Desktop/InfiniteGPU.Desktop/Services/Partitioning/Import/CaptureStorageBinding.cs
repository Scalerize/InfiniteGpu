using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using InfiniteGPU.Compute.Hub;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Bind the exporter's logical state to a checked physical directory. A different
/// storage order becomes a real operator on the graph before shape and memory planning.</summary>
internal sealed class CaptureStorageBinding(GraphProto graph)
{
    private readonly List<NodeProto> _prefix = [];
    private HashSet<string>? _names;

    internal void Bind(SnapshotShard shard, OnnxExternalTensor logical, TensorProto tensor)
    {
        if (shard.Storage is not { } storage) return;
        var local = logical with { Location = shard.Remote };
        local.OffsetIn(new GraphAsset(shard.Bytes, storage.Logical));
        string prefix = shard.Component == null ? "" : $"infinitegpu.component.{shard.Component}.";
        if (!logical.Name.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException("A storage view refers to another component.");
        var binding = storage.Resolve(logical.Name[prefix.Length..]);
        var read = binding.Tensor;
        tensor.ExternalData.Single(d => d.Key == "offset").Value = read.Offset.ToString(CultureInfo.InvariantCulture);
        if (binding.Permutation is not { } order) return;
        string original = tensor.Name, raw = prefix + read.Name;
        _names ??= graph.Initializer.Select(t => t.Name).Concat(graph.Input.Select(p => p.Name))
            .Concat(graph.Node.SelectMany(n => n.Output)).ToHashSet(StringComparer.Ordinal);
        if (!_names.Add(raw)) throw new InvalidDataException("A storage view shadows a graph value.");
        tensor.Name = raw;
        tensor.Dims.Clear();
        tensor.Dims.Add(read.Dimensions);
        var perm = new AttributeProto { Name = "perm", Type = AttributeProto.Types.AttributeType.Ints };
        perm.Ints.Add(order.Select(i => (long)i));
        _prefix.Add(new NodeProto
        {
            OpType = "Transpose", Input = { raw }, Output = { original }, Attribute = { perm }
        });
    }

    internal void Complete()
    {
        if (_prefix.Count == 0) return;
        if (_prefix.Count + graph.Node.Count > 65536)
            throw new InvalidDataException("The graph and its storage conversions exceed the operator limit.");
        _prefix.AddRange(graph.Node);
        graph.Node.Clear();
        graph.Node.Add(_prefix);
    }
}
