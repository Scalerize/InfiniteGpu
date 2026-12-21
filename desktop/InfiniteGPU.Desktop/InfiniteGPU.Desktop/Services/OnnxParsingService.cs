using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Google.Protobuf;
using Onnx;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.Desktop.Services;

public class OnnxParsingService
{
    public ModelProto Deserialize(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length == 0) throw new ArgumentException("Empty ONNX model.", nameof(data));
        try
        {
            return new OnnxEnvelope(false, false, default).Read(data);
        }
        catch (InvalidProtocolBufferException ex)
        {
            throw new InvalidOperationException("Invalid ONNX protobuf format.", ex);
        }
    }

    // The compiler owns the source bytes for the duration of enumeration. No mutable
    // protobuf object bearing a borrowed weight escapes this path.
    internal ModelProto ReadForCompilation(byte[] data, bool packageProvided, CancellationToken token) =>
        new OnnxEnvelope(true, packageProvided, token).Read(data);

    public byte[] Serialize(ModelProto model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return model.ToByteArray();
    }

    public ModelProto CreateSubModel(ModelProto originalModel, PartitionNode partition)
    {
        ArgumentNullException.ThrowIfNull(originalModel);
        ArgumentNullException.ThrowIfNull(partition);
        if (partition.Analysis is not { } analysis || !ReferenceEquals(analysis.Model, originalModel))
            throw new ArgumentException("Use a partition produced for this model by OnnxPartitionerService.", nameof(partition));
        // Preserve the public method's independent mutable result. The streaming writer below
        // serializes immediately and can safely reuse immutable protobuf fields.
        return CreateView(partition, default).Clone();
    }

    internal static ModelProto CreateView(PartitionNode stage, CancellationToken token)
    {
        var analysis = stage.Analysis!;
        var source = analysis.Model.Graph;
        var model = analysis.CreateHeader();
        var graph = model.Graph = analysis.CreateGraph(stage.Id);
        var exported = new HashSet<string>(stage.OutputNames, StringComparer.Ordinal);
        foreach (var name in stage.InputNames) graph.Input.Add(analysis[name].Declaration);
        foreach (var name in stage.OutputNames) graph.Output.Add(analysis[name].Declaration);

        foreach (int index in stage.NodeIndices)
        {
            token.ThrowIfCancellationRequested();
            var node = source.Node[index];
            graph.Node.Add(node);
            foreach (var output in node.Output)
                if (output.Length != 0 && !exported.Contains(output))
                    graph.ValueInfo.Add(analysis[output].Declaration);
        }
        foreach (var key in stage.WeightNames)
        {
            token.ThrowIfCancellationRequested();
            var value = analysis[key];
            if (value.Dense != null) graph.Initializer.Add(analysis.Weights.Materialize(value.Dense, token));
            else if (value.Sparse != null) graph.SparseInitializer.Add(value.Sparse);
            else throw new InvalidOperationException("Unknown stage initializer.");
        }
        return model;
    }

    public object GetInputOutputNames(ModelProto model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var graph = model.Graph ?? throw new InvalidOperationException("Missing ONNX graph.");
        var weights = new HashSet<string>(graph.Initializer.Select(t => t.Name), StringComparer.Ordinal);
        foreach (var sparse in graph.SparseInitializer)
            if (sparse.Values != null) weights.Add(sparse.Values.Name);
        return Names(graph.Input.Select(v => v.Name).Where(name => name.Length > 0 && !weights.Contains(name)),
            graph.Output.Select(v => v.Name).Where(name => name.Length > 0));
    }

    public object GetInputOutputNames(string path, CancellationToken token = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, FileOptions.RandomAccess);
        var (inputs, outputs) = new OnnxSignatureReader(stream, token).Read();
        return Names(inputs, outputs);
    }

    private static object Names(IEnumerable<string> inputs, IEnumerable<string> outputs) => new
    {
        inputs = inputs.Select(name => new { name }).ToArray(),
        outputs = outputs.Select(name => new { name }).ToArray()
    };
}
