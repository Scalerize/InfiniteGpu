using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Google.Protobuf;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Bind the local export to immutable Hub files only after verifying its interface and digest.</summary>
internal static partial class OnnxCapture
{
    internal static byte[] Bind(CheckpointSnapshot snapshot, byte[] graph, byte[] proof, long maximum,
        CancellationToken ct, Action<CaptureManifest, ModelProto>? verify = null)
    {
        ct.ThrowIfCancellationRequested();
        var manifest = CaptureManifest.Verify(proof, graph);
        if (manifest.Source.Kind != snapshot.Library || manifest.Source.Revision != snapshot.Revision ||
            manifest.Mode != "inference" || graph.Length > maximum || manifest.Source.Sha256 != snapshot.Fingerprint())
            throw new InvalidDataException("This capture was produced for a different source.");
        var model = new OnnxEnvelope(true, true, ct).Read(graph);
        Check(model, manifest);
        verify?.Invoke(manifest, model);
        return BindState(snapshot, model, manifest, maximum, ct);
    }

    /// <summary>Bind the parameter-free storage references before the gradient graph is uploaded.
    /// The optimizer graph and its vector are independently verified and remain byte-identical.</summary>
    internal static byte[] BindTraining(CheckpointSnapshot snapshot, ModelProto model, CaptureManifest manifest,
        long maximum, CancellationToken ct)
    {
        if (manifest is not { Mode: "gradients", TrainingArtifacts.Frozen: not null } ||
            manifest.Source.Kind != snapshot.Library || manifest.Source.Revision != snapshot.Revision ||
            manifest.Source.Sha256 != snapshot.Fingerprint()) throw new InvalidDataException("Changed training source.");
        Check(model, manifest);
        manifest.TrainingArtifacts.VerifyBindings(manifest);
        return BindState(snapshot, model, manifest, maximum, ct);
    }

    private static byte[] BindState(CheckpointSnapshot snapshot, ModelProto model, CaptureManifest manifest,
        long maximum, CancellationToken ct)
    {
        var aliases = snapshot.AllShards.ToDictionary(s => s.Alias, StringComparer.Ordinal);
        var pending = snapshot.Adapters.Select(a => a.Shard.Alias).ToHashSet(StringComparer.Ordinal);
        if (manifest.TrainingArtifacts?.Frozen is { Selection: "adapter" } training)
        {
            // Mutable factors are initialized in the graph and never re-fetched by frozen stages.
            if (pending.Count != 1 || training.Parameters.Any(p => !pending.Contains(p.File)))
                throw new InvalidDataException("The selected factors do not belong to this adapter.");
            pending.Clear();
        }
        var physical = manifest.ExternalWeights?.ToDictionary(w => w.Name, StringComparer.Ordinal);
        var storageBindings = new CaptureStorageBinding(model.Graph);
        int references = 0;
        foreach (var tensor in model.Graph.Initializer)
        {
            ct.ThrowIfCancellationRequested();
            if (tensor.DataLocation != TensorProto.Types.DataLocation.External && tensor.ExternalData.Count == 0) continue;
            var range = OnnxExternalTensor.Read(tensor, true);
            if (physical != null && (!physical.Remove(range.Name, out var storage) ||
                range.Location != storage.File || range.Offset != storage.Offset || range.Bytes != storage.Bytes ||
                range.Type != (int)ValueShape.Parse(storage.Dtype) || !range.Dimensions.AsSpan().SequenceEqual(storage.Shape)))
                throw new InvalidDataException("A captured initializer differs from the declared storage.");
            if (range.Location == null || !aliases.TryGetValue(range.Location, out var file) ||
                range.Offset is not >= 8 || range.Length != range.Bytes || range.Offset > file.Bytes - range.Bytes)
                throw new InvalidDataException("An external initializer is missing from this capture.");
            storageBindings.Bind(file, range, tensor);
            tensor.ExternalData.Single(d => d.Key == "location").Value = file.Remote;
            pending.Remove(file.Alias);
            references++;
        }
        if (references == 0 || pending.Count != 0 || physical?.Count > 0)
            throw new InvalidDataException("Missing captured weights.");
        storageBindings.Complete();
        OnnxConstraints.Attach(model, manifest);
        if (model.CalculateSize() > maximum) throw OnnxEnvelope.Limits();
        return model.ToByteArray();
    }

}
