using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using global::Onnx;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Bind only top-level, external byte streams. Planning never loads an image library.</summary>
internal sealed class ImageDecoderPlan
{
    internal const int MinimumOpset = 20;
    internal ModelProto Model { get; }
    internal IReadOnlySet<string> Streams { get; }

    private ImageDecoderPlan(ModelProto model, HashSet<string> streams)
    {
        Model = model;
        Streams = streams;
    }

    internal static bool Matches(string? operation, string? domain) =>
        operation == "ImageDecoder" && domain is "" or "ai.onnx";
    internal static bool Matches(NodeProto node) => Matches(node.OpType, node.Domain);

    internal static ImageDecoderPlan? Create(ModelProto model, CancellationToken token)
    {
        if (!model.Graph.Node.Any(Matches)) return null;
        return new(model, Inspect(model, token) ?? throw Unsupported());
    }

    internal static HashSet<string>? Inspect(ModelProto model, CancellationToken token)
    {
        var versions = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var import in model.OpsetImport)
            if (!versions.TryAdd(import.Domain, import.Version)) return null;
        var ports = model.Graph.Input.Where(p => p.Type?.TensorType is { ElemType: 2 } type &&
            type.Shape?.Dim.Count is null or 1).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        ports.ExceptWith(model.Graph.Initializer.Select(t => t.Name));
        ports.ExceptWith(model.Graph.SparseInitializer.Select(t => t.Values.Name));
        return Inspect(model.Graph.Node, versions, ports, model.Graph.Input.Count, token);
    }

    // Both signature readers and the worker prove the same version, operand and attribute contract.
    // A missing hint only affects the picker. The worker always checks the submitted graph itself.
    internal static HashSet<string>? Inspect(IEnumerable<NodeProto> nodes, IReadOnlyDictionary<string, long> versions,
        IReadOnlySet<string> ports, int endpoints, CancellationToken token)
    {
        var streams = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            token.ThrowIfCancellationRequested();
            if (!Matches(node)) continue;
            if (++endpoints > OnnxEnvelope.MaxEndpoints || versions.GetValueOrDefault(node.Domain) < MinimumOpset ||
                TryFormat(node) == null || !ports.Contains(node.Input[0])) return null;
            streams.Add(node.Input[0]);
        }
        return streams;
    }

    internal static DecodedPixels Format(NodeProto node) => TryFormat(node) ?? throw Unsupported();

    private static DecodedPixels? TryFormat(NodeProto node) => OnnxOperations.BindPixels(node);

    internal static NotSupportedException Unsupported() =>
        new("ImageDecoder needs opset 20 or later, a direct uint8 vector and an RGB, BGR or Grayscale output.");
}
