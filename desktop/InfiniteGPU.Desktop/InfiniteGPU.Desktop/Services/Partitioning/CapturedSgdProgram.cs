using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Bind the pure backward program and its terminal gradient ports to a single committed
/// parameter version. Never expose a mutable parameter as a caller-supplied activation.</summary>
internal sealed class CapturedSgdProgram
{
    internal sealed record Parameter(string Name, string Gradient, long[] Dimensions, int Elements);
    private readonly Parameter[] _parameters;
    private readonly ModelProto _model;
    private readonly string _loss;
    internal CaptureManifest Manifest { get; }
    internal IReadOnlySet<string> SharedInputs { get; }
    internal IReadOnlyDictionary<string, long>? PinnedFiles { get; init; }
    internal string ParameterSha256 { get; }

    internal CapturedSgdProgram(CapturedSgdDto spec, TrainingRoundDto round,
        byte[] manifest, byte[] program, byte[] source, CancellationToken token, byte[]? indexedGraph = null)
    {
        token.ThrowIfCancellationRequested();
        TrainingShardPlanner.ValidateRound(round);
        if (!BitConverter.IsLittleEndian || round.GlobalBatchSize != 0 || round.Workers.Count != 0 ||
            round.BaseCheckpoint is not { } basis || round.ExpectedSourceSha256 == null ||
            !SameDigest(spec.ManifestSha256, Convert.ToHexString(SHA256.HashData(manifest))) ||
            !SameDigest(round.ExpectedSourceSha256, Convert.ToHexString(SHA256.HashData(source))))
            throw new InvalidDataException("The captured program requires the assigned manifest and source checkpoint.");

        Manifest = CaptureManifest.Verify(manifest, program);
        var training = Manifest.TrainingArtifacts ?? throw new InvalidDataException("Missing training artifacts.");
        training.VerifyBindings(Manifest);
        _loss = Manifest.Outputs.Single(p => p.Role == "loss").Name;
        if (!SameDigest(spec.ProgramSha256, Manifest.Graph.Sha256) ||
            !SameDigest(spec.GraphSha256, training.GraphSha256) ||
            !SameDigest(spec.CheckpointSha256, training.Checkpoint.Sha256) ||
            !SameDigest(basis.Sha256, training.Checkpoint.Sha256) ||
            spec.CheckpointBytes != training.Checkpoint.Bytes || basis.Bytes != spec.CheckpointBytes ||
            round.Index == 0 && (source.LongLength != basis.Bytes || !SameDigest(round.ExpectedSourceSha256, basis.Sha256)) ||
            spec.Loss != _loss || spec.Gradients == null ||
            !spec.Gradients.SequenceEqual(training.Parameters.Select(p => p.Gradient), StringComparer.Ordinal))
            throw new InvalidDataException("The capture, training assignment and optimizer disagree.");

        var parameters = Manifest.Inputs.Where(p => p.Role == "parameter").ToDictionary(p => p.Name, StringComparer.Ordinal);
        _parameters = training.Parameters.Select(binding =>
        {
            var port = parameters[binding.Name];
            if (port.Dtype != "float32" || !port.Default || port.Shape.Length > 32 ||
                port.Shape.Any(d => d.Size is null or < 1))
                throw new NotSupportedException("A partitioned SGD parameter must have a fixed FP32 initializer.");
            var shape = port.Shape.Select(d => d.Size!.Value).ToArray();
            int elements = shape.Aggregate(1, (size, d) => checked((int)(size * d)));
            return new Parameter(port.Name, binding.Gradient, shape, elements);
        }).ToArray();

        TrainingPackage.Verify(Manifest, spec.Weights);
        if (indexedGraph != null && spec.Weights == null)
            throw new InvalidDataException("Unexpected external weights.");
        _model = new OnnxEnvelope(true, spec.Weights != null, token).Read(indexedGraph ?? program);
        // Validate the unmodified public interface first. Only the private working copy gains
        // shape guards and mutable parameter values. The proof always covers the source bytes.
        OnnxCapture.Check(_model, Manifest);
        OnnxConstraints.Attach(_model, Manifest, alreadyBound: spec.Weights != null);
        var graph = _model.Graph;
        var initializers = graph.Initializer.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var inputs = graph.Input.ToDictionary(p => p.Name, StringComparer.Ordinal);
        var outputs = graph.Output.ToDictionary(p => p.Name, StringComparer.Ordinal);
        // Only the loss and trainable gradients leave the complete program. Optional
        // predictions and input adjoints are not destinations of this optimizer.
        graph.Output.Clear();
        foreach (var name in spec.Gradients.Prepend(_loss))
        {
            if (!outputs.TryGetValue(name, out var output) || output.Type?.TensorType?.ElemType != 1)
                throw new InvalidDataException("A named FP32 loss or gradient is missing.");
            graph.Output.Add(output);
        }

        int elements = _parameters.Sum(p => p.Elements);
        if (elements > (Array.MaxLength - TrainingCheckpointEncoding.HeaderBytes) / sizeof(float))
            throw new NotSupportedException("The trainable FP32 vector exceeds the checkpoint size limit.");
        if (round.Index > 0)
            TrainingParameterHeader.ValidateGlobal(source.AsSpan(0, Math.Min(source.Length, TrainingCheckpointEncoding.HeaderBytes)),
                source.LongLength, elements, round, training.GraphSha256);
        int offset = TrainingCheckpointEncoding.HeaderBytes;
        using var version = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var p in _parameters)
        {
            token.ThrowIfCancellationRequested();
            if (!inputs.Remove(p.Name, out var port) || port.Type?.TensorType?.ElemType != 1 ||
                !initializers.TryGetValue(p.Name, out var weight) || weight.DataType != 1 ||
                !p.Dimensions.SequenceEqual(weight.Dims) || weight.ExternalData.Count != 0 ||
                weight.Int32Data.Count != 0 || weight.Int64Data.Count != 0 || weight.DoubleData.Count != 0 ||
                weight.Uint64Data.Count != 0 || weight.StringData.Count != 0 || weight.Segment != null ||
                !(weight.RawData.Length == sizeof(float) * p.Elements && weight.FloatData.Count == 0 ||
                  weight.RawData.IsEmpty && weight.FloatData.Count == p.Elements))
                throw new InvalidDataException("The graph has an invalid or missing SGD initializer.");

            if (round.Index > 0)
            {
                weight.FloatData.Clear();
                weight.RawData = UnsafeByteOperations.UnsafeWrap(source.AsMemory(offset, sizeof(float) * p.Elements));
                offset = checked(offset + sizeof(float) * p.Elements);
            }
            ReadOnlySpan<byte> bytes = weight.RawData.IsEmpty
                ? MemoryMarshal.AsBytes(weight.FloatData.ToArray().AsSpan()) : weight.RawData.Span;
            foreach (float value in MemoryMarshal.Cast<byte, float>(bytes))
                if (!float.IsFinite(value)) throw new InvalidDataException("A trainable parameter is not finite.");
            version.AppendData(bytes);
            graph.Input.Remove(port);
        }
        if (!inputs.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(training.Inputs.Select(p => p.Name)))
            throw new InvalidDataException("A supplied input could override a captured parameter.");
        var shared = TrainingInputAxes.SharedNames(inputs.Values.Select(p => (p.Name, MicroBatches.Symbols(p))));
        if (!shared.SetEquals(TrainingInputAxes.SharedNames(training.Inputs.Select(p =>
                (p.Name, p.Shape.Select(d => d.Symbol).ToArray())))))
            throw new InvalidDataException("The graph and capture disagree on the shared inputs.");
        SharedInputs = shared;
        ParameterSha256 = Convert.ToHexString(version.GetHashAndReset());
    }

    internal byte[] Freeze()
    {
        if (Manifest.TrainingArtifacts?.Frozen != null && PinnedFiles is not { Count: > 0 })
            throw new InvalidOperationException("The compiler has not validated the frozen weights.");
        return _model.ToByteArray();
    }

    internal (double Loss, (string Name, long[] Dimensions, float[] Values)[] Gradients) ReadOutputs(
        IReadOnlyList<OnnxInferenceOutput> outputs)
    {
        var named = outputs.ToDictionary(output => output.Name, StringComparer.Ordinal);
        if (named.Count != _parameters.Length + 1 || !named.TryGetValue(_loss, out var loss) ||
            loss is not { ElementType: "float32", Dimensions.Length: 0, Data: float[] { Length: 1 } scalar } ||
            !float.IsFinite(scalar[0]))
            throw new InvalidDataException("A single finite scalar loss is required.");
        var gradients = new (string Name, long[] Dimensions, float[] Values)[_parameters.Length];
        for (int i = 0; i < _parameters.Length; ++i)
        {
            var p = _parameters[i];
            if (!named.TryGetValue(p.Gradient, out var gradient) ||
                gradient is not { ElementType: "float32", Dimensions: { } shape, Data: float[] values } ||
                values.Length != p.Elements || !shape.Select(d => (long)d).SequenceEqual(p.Dimensions))
                throw new InvalidDataException("A gradient and its parameter have different shapes.");
            gradients[i] = (p.Name, p.Dimensions, values);
        }
        return (scalar[0], gradients);
    }

    private static bool SameDigest(string actual, string expected) =>
        TrainingShardPlanner.IsDigest(actual) && actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
}
