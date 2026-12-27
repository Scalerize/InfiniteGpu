using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>The requester's PC owns the mapping from local aliases to immutable Hub files.
/// This is the only rewriting step before the graph and its proof are pinned for every round.</summary>
internal static class FrozenDerivative
{
    internal static (byte[] Graph, byte[] Manifest) Bind(CheckpointSnapshot snapshot, TrainingSelection selection,
        byte[] trainable, byte[] graph, byte[] proof, long maximum, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        selection.Validate(snapshot.Fingerprint());
        var manifest = CaptureManifest.Verify(proof, graph);
        if (manifest.TrainingArtifacts is not { Frozen: { } state } training || graph.Length > maximum)
            throw Invalid();
        training.VerifyBindings(manifest);
        if (!selection.Parameters.SequenceEqual(state.Parameters)) throw Invalid();
        var values = state.InitialValues(trainable);
        var model = new OnnxEnvelope(true, true, ct).Read(graph);
        var parameters = model.Graph.Initializer.ToDictionary(t => t.Name, StringComparer.Ordinal);
        foreach (var binding in training.Parameters)
        {
            ct.ThrowIfCancellationRequested();
            if (!values.TryGetValue(binding.Parameter, out var expected) ||
                !parameters.TryGetValue(binding.Name, out var actual) || actual.DataType != 1 ||
                actual.ExternalData.Count > 0 || actual.DataLocation == TensorProto.Types.DataLocation.External ||
                !actual.Dims.SequenceEqual(expected.Dimensions) || !Exact(actual, expected.Bytes.Span)) throw Invalid();
        }
        byte[] bound = OnnxCapture.BindTraining(snapshot, model, manifest, maximum, ct);
        var root = JsonNode.Parse(proof)?.AsObject() ?? throw Invalid();
        var descriptor = root["graph"]?.AsObject() ?? throw Invalid();
        descriptor["captureSha256"] = manifest.Graph.Sha256;
        descriptor["bytes"] = bound.Length;
        descriptor["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bound));
        byte[] updated = JsonSerializer.SerializeToUtf8Bytes(root);
        if (updated.Length > 32 << 20) throw Invalid();
        return (bound, updated);
    }

    private static bool Exact(TensorProto tensor, ReadOnlySpan<byte> expected)
    {
        if (tensor.RawData.Length != 0)
            return tensor.FloatData.Count == 0 && tensor.RawData.Span.SequenceEqual(expected);
        return (long)tensor.FloatData.Count * 4 == expected.Length &&
            MemoryMarshal.AsBytes(tensor.FloatData.ToArray().AsSpan()).SequenceEqual(expected);
    }

    internal static void VerifyOptimizer(CaptureManifest proof, ModelProto training)
    {
        var frozen = proof.TrainingArtifacts?.Frozen;
        if (frozen == null)
        {
            if (training.Graph.Input.Any(p => FrozenWeightPorts.IsPrivate(p.Name))) throw Invalid();
            return;
        }
        var identity = training.MetadataProps.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        if (!identity.TryGetValue(FrozenWeightPorts.SourceKey, out var source) || source != proof.Source.Sha256 ||
            !identity.TryGetValue(FrozenWeightPorts.RevisionKey, out var revision) || revision != proof.Source.Revision ||
            !identity.TryGetValue(FrozenWeightPorts.TrainableKey, out var trainable) || trainable != frozen.TrainableSha256)
            throw Invalid();

        var weights = proof.ExternalWeights!.ToDictionary(w => w.Name, StringComparer.Ordinal);
        var ports = frozen.Ports.ToDictionary(p => p.Name, StringComparer.Ordinal);
        if (training.Graph.Initializer.Any(t => FrozenWeightPorts.IsPrivate(t.Name))) throw Invalid();
        foreach (var input in training.Graph.Input.Where(p => FrozenWeightPorts.IsPrivate(p.Name)))
        {
            if (!ports.Remove(input.Name, out var port) || !weights.TryGetValue(port.Weight, out var expected) ||
                input.Type?.TensorType is not { Shape: { } shape } tensor ||
                (int)ValueShape.Parse(expected.Dtype) != tensor.ElemType || shape.Dim.Count != expected.Shape.Length ||
                shape.Dim.Where((axis, i) => axis.ValueCase != TensorShapeProto.Types.Dimension.ValueOneofCase.DimValue ||
                    axis.DimValue != expected.Shape[i]).Any()) throw Invalid();
        }
        if (ports.Count != 0 || training.Graph.Input.Count - frozen.Ports.Length > OnnxEnvelope.MaxEndpoints)
            throw Invalid();
    }

    private static InvalidDataException Invalid() =>
        new("The portable derivative, optimizer and selected parameters do not describe the same frozen model.");
}
