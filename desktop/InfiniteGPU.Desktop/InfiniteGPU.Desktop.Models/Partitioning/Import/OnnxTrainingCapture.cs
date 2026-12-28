using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed record TrainingObjective(string Kind, string Output, string? Target, string[] Parameters)
{
    internal DifferentiatedProgram Derive(byte[] source, byte[] request, long maximum, CancellationToken ct) =>
        OnnxDifferentiation.Derive(source, new(Kind, Output, Target), Parameters, [], request, maximum, ct);

    internal byte[] Request(byte[] source, CancellationToken ct)
    {
        static bool Name(string? value) =>
            !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Any(char.IsControl);
        if (!Name(Output) || Kind is not ("mse" or "crossEntropy" or "loss") ||
            (Kind == "loss" ? Target != null : !Name(Target)) ||
            Parameters is not { Length: > 0 and <= 4096 } || Parameters.Any(p => !Name(p)) ||
            Parameters.Distinct(StringComparer.Ordinal).Count() != Parameters.Length)
            throw new InvalidDataException("Choose a training objective and the parameters to update.");
        var graph = new OnnxEnvelope(true, false, ct).Read(source).Graph;
        var parameters = graph.Initializer.Where(t => t.DataType == (int)TensorProto.Types.DataType.Float)
            .Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        if (!graph.Output.Any(output => output.Name == Output) || !parameters.IsSupersetOf(Parameters) ||
            Target != null && (graph.Input.Any(i => i.Name == Target) || graph.Output.Any(o => o.Name == Target) ||
                graph.Initializer.Any(t => t.Name == Target)))
            throw new InvalidDataException("Choose existing FP32 parameters, a model output and a new target name.");
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, source = new { kind = "onnx", path = "model.onnx" },
            training = new
            {
                parameters = Parameters,
                objective = Kind == "loss" ? null : new { kind = Kind, output = Output, target = Target },
                loss = Kind == "loss" ? Output : null
            }
        }, Protocol);
    }

    private static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
}

/// <summary>Validate the portable derivative before any of the three execution files can be uploaded.</summary>
internal static class OnnxTrainingCapture
{
    /// <summary>Take only the verified joint graph from the architecture exporter. All sources
    /// produce their actual training graph, optimizer and starting checkpoint here.</summary>
    internal static CapturedProgram Assemble(CapturedProgram derivative, long limit, CancellationToken ct)
    {
        if (derivative is not { Processor: null, Files: null, PrivateTensors: null })
            throw new InvalidDataException("Unexpected derivative payload.");
        var artifacts = SgdCompiler.Compile(derivative.Graph, derivative.Manifest, limit, ct);
        return new(derivative.Graph, artifacts.Attach(derivative.Manifest),
            new(artifacts.Training, artifacts.Optimizer, artifacts.Checkpoint));
    }

    internal static (OnnxSignature Signature, CaptureManifest Manifest) Verify(byte[] graph, byte[] proof, byte[] training, byte[] optimizer,
        byte[] checkpoint, string sourceDigest, TrainingObjective? objective, CancellationToken ct,
        OnnxPackageDto? package = null)
    {
        ct.ThrowIfCancellationRequested();
        var manifest = CaptureManifest.Verify(proof, graph);
        if (manifest.Source.Sha256 != sourceDigest || manifest.TrainingArtifacts is not { } bundle)
            throw new InvalidDataException("Training capture does not match the selected source.");
        TrainingPackage.Verify(manifest, package);
        OnnxCapture.Check(new OnnxEnvelope(true, package != null, ct).Read(graph), manifest);
        bundle.Verify(manifest, training, optimizer, checkpoint);
        if (objective != null && (manifest.Source.Kind != "onnx" ||
            !objective.Parameters.ToHashSet(StringComparer.Ordinal).SetEquals(bundle.Parameters.Select(p => p.Parameter))))
            throw new InvalidDataException("Training capture does not match the selected parameters.");
        var model = new OnnxEnvelope(true, false, ct, privateInputs: bundle.Frozen?.Ports.Length ?? 0).Read(training);
        FrozenDerivative.VerifyOptimizer(manifest, model);
        var update = new OnnxEnvelope(true, false, ct, optimizer: true).Read(optimizer);
        if (update.Graph.Initializer.Count != 0 || update.Graph.SparseInitializer.Count != 0 ||
            update.Graph.Output is not [var flag] || flag.Type?.TensorType is not { } tensor ||
            update.Graph.Node.Count == 2 && tensor.Shape?.Dim.Count != 0 ||
            !SgdOptimizer.IsStateless(update.Graph.Node.Select(n => new SgdOptimizer.Node(
                n.Domain, n.OpType, n.Input, n.Output, n.Attribute.Count)).ToArray(), flag.Name, tensor.ElemType))
            throw new InvalidDataException("A stateless SGD optimizer is required.");
        if (model.Graph.Output.Count == 0 || model.Graph.Output[0].Name != bundle.Loss)
            throw new InvalidDataException("Training requires the selected scalar loss.");
        var shared = TrainingInputAxes.SharedNames(bundle.Inputs.Select(p =>
            (p.Name, p.Shape.Select(d => d.Symbol).ToArray())));
        var inputs = bundle.Inputs.Select(p => new OnnxPort(p.Name, p.Dtype,
            p.Shape.Select(axis => axis.Size ?? -1).ToArray()) { Shared = shared.Contains(p.Name) }).ToArray();
        if (objective?.Target is { } target && !inputs.Any(i => i.Name == target))
            throw new InvalidDataException("Missing training target.");
        return (new(inputs, new[] { new OnnxPort(bundle.Loss, "float32", []) }), manifest);
    }
}
