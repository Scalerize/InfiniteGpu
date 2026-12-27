using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Inference;

/// <summary>Read only graph input declarations. Never materialize initializer data just to type inline JSON.</summary>
internal static class ModelInputs
{
    internal static Dictionary<string, ValueInfoProto> Read(byte[]? model, CancellationToken ct)
    {
        var result = new Dictionary<string, ValueInfoProto>(StringComparer.Ordinal);
        if (model is null) return result;
        var source = new OnnxFields(model);
        bool seen = false;
        int fields = 0, bytes = 0;
        while (source.Next())
        {
            ct.ThrowIfCancellationRequested();
            if (++fields > 400000) throw OnnxEnvelope.Limits();
            if (source.Number != ModelProto.GraphFieldNumber) continue;
            if (seen || (source.Tag & 7) != 2) throw Invalid();
            seen = true;
            var graph = new OnnxFields(source.Payload);
            while (graph.Next())
            {
                ct.ThrowIfCancellationRequested();
                if (++fields > 400000) throw OnnxEnvelope.Limits();
                if (graph.Number != GraphProto.InputFieldNumber) continue;
                if ((graph.Tag & 7) != 2 || result.Count >= OnnxEnvelope.MaxEndpoints ||
                    graph.Payload.Length > OnnxEnvelope.MaxDeclarationBytes ||
                    (bytes += graph.Payload.Length) > OnnxEnvelope.MaxInputMetadataBytes)
                    throw OnnxEnvelope.Limits();
                OnnxEnvelope.CheckDeclaration(graph.Payload);
                var item = ValueInfoProto.Parser.ParseFrom(graph.Payload.Span);
                if (string.IsNullOrWhiteSpace(item.Name) || !result.TryAdd(item.Name, item)) throw Invalid();
            }
        }
        if (!seen) throw Invalid();
        return result;
    }

    // A filename and a uint8 declaration are not proof of an encoded image.
    // Borrow initializer data only on this path and leave the pixel work to the worker.
    internal static IReadOnlySet<string> ImagePorts(byte[]? model, CancellationToken token)
    {
        if (model == null) throw ImageDecoderPlan.Unsupported();
        return ImageDecoderPlan.Create(new OnnxEnvelope(true, true, token).Read(model), token)?.Streams
            ?? throw ImageDecoderPlan.Unsupported();
    }

    internal static NamedOnnxValue EncodedImage(IReadOnlySet<string> ports, string name, byte[] payload, int remaining)
    {
        if (payload.Length > remaining) throw TensorCodec.Oversize();
        if (!ports.Contains(name)) throw ImageDecoderPlan.Unsupported();
        return TensorCodec.FromRaw(name, 2, [payload.Length], payload, payload);
    }

    private static InvalidDataException Invalid() => new("Invalid ONNX graph inputs.");
}
