using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Training;

internal sealed record SgdArtifacts(CaptureTraining Description, byte[] Training, byte[] Optimizer, byte[] Checkpoint)
{
    internal byte[] Attach(ReadOnlyMemory<byte> proof)
    {
        // Preserve the exporter's schema evidence, including format-specific fields outside the typed contract.
        using var source = JsonDocument.Parse(proof, new JsonDocumentOptions { AllowDuplicateProperties = false });
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            foreach (var member in source.RootElement.EnumerateObject())
                if (!member.NameEquals("trainingArtifacts")) member.WriteTo(json);
            json.WritePropertyName("trainingArtifacts");
            JsonSerializer.Serialize(json, Description, JsonSerializerOptions.Web);
            json.WriteEndObject();
        }
        if (stream.Length > 32 << 20) throw new InvalidDataException("The capture manifest is too large.");
        return stream.ToArray();
    }
}

/// <summary>Lower a verified forward and backward graph to the same ORT Training ABI for every source format.</summary>
internal static partial class SgdCompiler
{
    private const string TrainingDomain = "com.microsoft";
    private const string Reset = "lazy_reset_grad";

    internal static SgdArtifacts Compile(byte[] graph, byte[] proof, long maximum, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (graph.Length > maximum || graph.Length >= 512 << 20) throw Invalid();
        var capture = CaptureManifest.Verify(proof, graph);
        if (capture.Mode != "gradients") throw Invalid();
        var frozen = capture.TrainingArtifacts?.Frozen;
        capture.TrainingArtifacts?.VerifyBindings(capture);
        if ((capture.ExternalWeights is { Length: > 0 }) != (frozen != null)) throw Invalid();
        var model = new OnnxEnvelope(true, frozen != null, ct).Read(graph);
        OnnxCapture.Check(model, capture);
        if (model.IrVersion is < 4 or > 10 || model.OpsetImport is not [{ Domain: "", Version: >= 13 and <= 21 }] ||
            model.Graph.SparseInitializer.Count != 0) throw Invalid();

        var inputs = capture.Inputs.Where(p => p.Role == "input").ToArray();
        if (!inputs.Any(p => p.Shape.Length > 0)) throw Invalid();
        var parameters = Parameters(model.Graph, capture);
        string loss = Prepare(model.Graph, capture, parameters, ct);
        if (frozen != null) Detach(model, capture, frozen, parameters[0].Tensor.Name, ct);
        Accumulate(model.Graph, parameters);
        model.OpsetImport.Add(new OperatorSetIdProto { Domain = TrainingDomain, Version = 1 });

        long remaining = (512L << 20) - graph.Length;
        byte[] Save(ModelProto artifact)
        {
            ct.ThrowIfCancellationRequested();
            int size = artifact.CalculateSize();
            if (size > maximum || size > remaining) throw Invalid();
            remaining -= size;
            return artifact.ToByteArray();
        }

        byte[] training = Save(model);
        byte[] optimizer = Save(Optimizer(model));
        byte[] checkpoint = OrtCheckpoint.Write(parameters.Select(p => p.Tensor).ToArray(),
            Math.Min(maximum, remaining), ct);

        ct.ThrowIfCancellationRequested();
        var pair = new byte[64];
        SHA256.HashData(training, pair.AsSpan(0, 32));
        SHA256.HashData(optimizer, pair.AsSpan(32));
        var description = new CaptureTraining("sgd",
            new("training.onnx", training.Length, Convert.ToHexStringLower(pair.AsSpan(0, 32))),
            new("optimizer.onnx", optimizer.Length, Convert.ToHexStringLower(pair.AsSpan(32))),
            new("initial.ckpt", checkpoint.Length, Convert.ToHexStringLower(SHA256.HashData(checkpoint))),
            Convert.ToHexStringLower(SHA256.HashData(pair)), parameters.Select(p => p.Binding).ToArray(), inputs, loss)
            { Frozen = frozen };
        description.VerifyBindings(capture with { TrainingArtifacts = description });
        return new(description, training, optimizer, checkpoint);
    }

    private sealed record Parameter(TensorProto Tensor, TrainingParameter Binding)
    {
        internal string Gradient => Binding.Name + "_grad";
        internal string Buffer => Gradient + ".accumulation.buffer";
        internal string Flag => Gradient + ".accumulation.out";
    }

    private static Parameter[] Parameters(GraphProto graph, CaptureManifest capture)
    {
        var tensors = new Dictionary<string, TensorProto>(StringComparer.Ordinal);
        foreach (var tensor in graph.Initializer)
            if (!tensors.TryAdd(tensor.Name, tensor)) throw Invalid();
        var gradients = capture.Outputs.Where(p => p is { Role: "gradient", Parameter: not null })
            .ToDictionary(p => p.Parameter!, p => p.Name, StringComparer.Ordinal);
        var selected = new List<Parameter>(gradients.Count);
        foreach (var port in capture.Inputs)
        {
            if (port.Role != "parameter") continue;
            if (port.Dtype != "float32" || port.Parameter == null ||
                !tensors.TryGetValue(port.Name, out var tensor) || tensor.Dims.Count != port.Shape.Length ||
                tensor.Dims.Where((d, i) => port.Shape[i].Size != d).Any()) throw Invalid();
            selected.Add(new(tensor, new(port.Name, port.Parameter, gradients[port.Parameter])));
        }
        if (selected.Count == 0 || graph.Input.Count + selected.Count + 1 > OnnxEnvelope.MaxEndpoints ||
            selected.Count + 1 > OnnxEnvelope.MaxEndpoints) throw Invalid();
        return selected.ToArray();
    }

    private static void Accumulate(GraphProto graph, Parameter[] parameters)
    {
        if (graph.Node.Count + parameters.Length > OnnxEnvelope.MaxNodes) throw Invalid();
        foreach (var p in parameters)
        {
            graph.Input.Add(Tensor(p.Buffer, ScalarType.Float32, p.Tensor.Dims));
            graph.Node.Add(new NodeProto
            {
                Domain = TrainingDomain, OpType = "InPlaceAccumulatorV2", Name = p.Flag,
                Input = { p.Buffer, p.Gradient, Reset }, Output = { p.Flag }
            });
            graph.Output.Add(Tensor(p.Flag, ScalarType.Bool, [1]));
        }
        graph.Input.Add(Tensor(Reset, ScalarType.Bool, [1]));
    }

    private static ModelProto Optimizer(ModelProto model)
    {
        // ORT initializes five inputs even for stateless SGD. Only three are consumed by the update node.
        var graph = new GraphProto { Name = "sgd" };
        graph.Input.Add(Tensor("learning_rate", ScalarType.Float32, [1]));
        graph.Input.Add(Tensor("step", ScalarType.Int64, [1]));
        foreach (string name in new[] { "params", "gradients", "first_order_moments" })
            graph.Input.Add(new ValueInfoProto
            {
                Name = name,
                Type = new TypeProto
                {
                    SequenceType = new TypeProto.Types.Sequence
                    {
                        ElemType = new TypeProto
                        {
                            TensorType = new TypeProto.Types.Tensor { ElemType = (int)ScalarType.Float32 }
                        }
                    }
                }
            });
        graph.Node.Add(new NodeProto
        {
            Name = "update", Domain = TrainingDomain, OpType = "SGDOptimizerV2",
            Input = { "learning_rate", "params", "gradients" }, Output = { "step_result" }
        });
        // The 1.19 CPU kernel emits [1] while the schema declares []. Normalize the completion flag only.
        graph.Node.Add(new NodeProto { OpType = "Squeeze", Input = { "step_result" }, Output = { "completed" } });
        graph.Output.Add(Tensor("completed", ScalarType.Bool, []));
        return new ModelProto { IrVersion = model.IrVersion, Graph = graph, OpsetImport = { model.OpsetImport } };
    }

    private static ValueInfoProto Tensor(string name, ScalarType type, IEnumerable<long> dimensions)
    {
        var shape = new TensorShapeProto();
        foreach (long axis in dimensions) shape.Dim.Add(new TensorShapeProto.Types.Dimension { DimValue = axis });
        return new ValueInfoProto
        {
            Name = name, Type = new TypeProto
            {
                TensorType = new TypeProto.Types.Tensor { ElemType = (int)type, Shape = shape }
            }
        };
    }

    private static InvalidDataException Invalid() =>
        new("The differentiated model cannot be used for bounded, deterministic SGD.");
}
