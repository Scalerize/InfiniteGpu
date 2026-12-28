using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using Google.Protobuf;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Check that an exported graph has precisely the approved contract.</summary>
internal sealed record LocalModuleGraph(byte[] Graph, OnnxSignature Signature, string Sha256)
{
    private sealed record Identity(string RequestSha256);

    internal static byte[] Bind(LocalModuleBundle bundle, CheckpointSnapshot snapshot, byte[] graph,
        byte[] proof, long maximum, CancellationToken ct) =>
        OnnxCapture.Bind(snapshot, graph, proof, maximum, ct,
            (manifest, model) => VerifyContract(bundle, proof, manifest, model, ct));

    internal static LocalModuleGraph Verify(LocalModuleBundle bundle, byte[] graph, byte[] proof, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (graph.Length is 0 or > LocalModuleBundle.MaximumGraphBytes) throw Invalid();
        var manifest = CaptureManifest.Verify(proof, graph);
        if (manifest.Source.Sha256 != bundle.SourceSha256) throw Invalid();
        var model = new OnnxEnvelope(true, false, ct).Read(graph);
        OnnxCapture.Check(model, manifest);
        VerifyContract(bundle, proof, manifest, model, ct);
        OnnxConstraints.Attach(model, manifest);
        if (model.CalculateSize() > LocalModuleBundle.MaximumGraphBytes) throw Invalid();
        // Send only the validated graph, never the source, paths or capture metadata.
        var data = model.ToByteArray();
        var signature = new OnnxSignature(model.Graph.Input.Select(OnnxPort.From).ToArray(),
            model.Graph.Output.Select(OnnxPort.From).ToArray())
            { KernelProfile = KernelProfileDto.ForCapture(GraphArithmetic.Inspect(model, GraphRequirements.Inspect(model), ct)) };
        if (signature.Inputs.Concat(signature.Outputs).Any(p => p.Shape == null || p.DataType == null))
            throw Invalid();
        return new(data, signature, Convert.ToHexStringLower(SHA256.HashData(data)));
    }

    private static void VerifyContract(LocalModuleBundle bundle, byte[] proof, CaptureManifest manifest,
        ModelProto model, CancellationToken ct)
    {
        if (bundle.Dynamic || bundle.Gradients ||
            JsonSerializer.Deserialize<Identity>(proof, LocalModuleBundle.Json)?.RequestSha256 != bundle.RequestSha256 ||
            manifest is not { Mode: "inference", Source.Kind: "module", TrainingArtifacts: null } ||
            manifest.Graph.IrVersion > 11 || manifest.Outputs.Any(v => v.Role != "output") ||
            !manifest.Outputs.Select(p => p.Name).SequenceEqual(bundle.Outputs)) throw Invalid();
        manifest.RequireExportGuards();
        bundle.VerifyInputs(manifest.Inputs);
        bundle.VerifyBounds(manifest.Dimensions, manifest.Relations);
        if (model.OpsetImport is not [{ Domain: "" or "ai.onnx", Version: 18 }] ||
            model.MetadataProps.Count != 0 || model.Graph.Initializer.Select(t => t.Name)
                .Intersect(model.Graph.Input.Select(i => i.Name), StringComparer.Ordinal).Any()) throw Invalid();
        CheckNodes(model.Graph, ct);
    }

    private static void CheckNodes(GraphProto graph, CancellationToken ct)
    {
        foreach (var node in graph.Node)
        {
            ct.ThrowIfCancellationRequested();
            if (node.Domain is not ("" or "ai.onnx") ||
                LibrarySchemas.Standard.Onnx(OperatorKey.Onnx(node.Domain, node.OpType, 18)) is not { } schema)
                throw Invalid();
            schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
            foreach (var attribute in node.Attribute)
            {
                if (attribute.G != null) CheckNodes(attribute.G, ct);
                foreach (var nested in attribute.Graphs) CheckNodes(nested, ct);
            }
        }
    }

    private static InvalidDataException Invalid() => new("Expected a complete local inference export.");
}
