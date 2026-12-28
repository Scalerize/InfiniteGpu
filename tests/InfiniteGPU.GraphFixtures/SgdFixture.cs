using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;

namespace InfiniteGPU.TrainingTests;

/// <summary>Local synthetic programs emitted by the capture bridge. Read the same named tensors
/// and initializers as the desktop. Expected arrays come from an independent PyTorch forward/backward.</summary>
internal sealed class SgdFixture
{
    internal sealed record Parameter(string Name, string Gradient, int[] Shape, float[] Values);
    internal string Name { get; }
    internal byte[] Graph { get; }
    internal byte[] ManifestBytes { get; }
    internal CapturedSgdDto Descriptor { get; }
    internal byte[] Training { get; }
    internal byte[] Optimizer { get; }
    internal byte[] Initial { get; }
    internal bool UpdateOnly { get; }
    internal NamedOnnxValue[] Inputs { get; }
    internal NamedOnnxValue[] Targets { get; }
    internal Parameter[] Parameters { get; }
    internal string Loss { get; }
    internal IReadOnlyDictionary<string, float[]> Expected { get; }
    internal sealed record ReferenceStep(double Loss, float[] Before, float[] Gradients, float[] After);
    internal ReferenceStep[] Reference { get; } = [];

    internal SgdFixture(string root, byte[]? linkedGraph = null, byte[]? linkedManifest = null,
        OnnxPackageDto? package = null, bool compile = false, SgdArtifacts? generated = null)
    {
        Name = Path.GetFileName(root);
        var directory = Path.Combine(root, "out");
        Graph = linkedGraph ?? Read("model.onnx");
        ManifestBytes = linkedManifest ?? Read("manifest.json");
        if (compile) generated = SgdCompiler.Compile(Graph, ManifestBytes, 512L << 20, default);
        if (generated != null)
        {
            var source = linkedGraph == null
                ? CaptureManifest.Verify(ManifestBytes, Graph)
                : CaptureManifest.Verify(Read("manifest.json"), Read("model.onnx"));
            var reference = source.TrainingArtifacts;
            reference?.Verify(source, Read("training.onnx"), Read("optimizer.onnx"), Read("initial.ckpt"));
            if (reference != null && (!generated.Description.Parameters.SequenceEqual(reference.Parameters) ||
                !generated.Description.Inputs.Select(p => p.Name).SequenceEqual(reference.Inputs.Select(p => p.Name))))
                throw new InvalidDataException("The compiler changed the training interface.");
            if (linkedGraph == null) ManifestBytes = generated.Attach(ManifestBytes);
        }
        var manifest = CaptureManifest.Verify(ManifestBytes, Graph);
        var artifacts = manifest.TrainingArtifacts ?? throw new InvalidDataException("Expected SGD artifacts.");
        Training = generated?.Training ?? Read("training.onnx");
        UpdateOnly = ModelProto.Parser.ParseFrom(Training).Graph.Input.Any(t => FrozenWeightPorts.IsPrivate(t.Name));
        Optimizer = generated?.Optimizer ?? Read("optimizer.onnx");
        Initial = generated?.Checkpoint ?? Read("initial.ckpt");
        artifacts.Verify(manifest, Training, Optimizer, Initial);
        var tensors = artifacts.Inputs.Select(port => ArrayFile(root, port.Name)).ToArray();
        // Only the explicit objective needs a distinct target binding. A captured
        // training module can consume every port as an ordinary named input.
        using var request = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "request.json")));
        var training = request.RootElement.GetProperty("training");
        var target = training.TryGetProperty("objective", out var objective)
            ? objective.GetProperty("target").GetString() : null;
        Inputs = tensors.Where(t => t.Name != target).Reverse().ToArray();
        Targets = tensors.Where(t => t.Name == target).ToArray();
        Loss = manifest.Outputs.Single(x => x.Role == "loss").Name;
        Descriptor = new CapturedSgdDto("manifest", Convert.ToHexStringLower(SHA256.HashData(ManifestBytes)),
            "program", manifest.Graph.Sha256, "training", false)
        {
            GraphSha256 = artifacts.GraphSha256,
            CheckpointSha256 = artifacts.Checkpoint.Sha256, CheckpointBytes = artifacts.Checkpoint.Bytes,
            Gradients = artifacts.Parameters.Select(x => x.Gradient).ToArray(),
            Loss = Loss, Weights = package
        };
        Expected = manifest.Outputs.Select(x => x.Name).ToDictionary(name => name,
            name => ArrayFile(Path.Combine(root, "expected"), name).AsTensor<float>().ToArray());
        var graph = ModelProto.Parser.ParseFrom(Graph).Graph;
        Parameters = artifacts.Parameters.Select(p =>
        {
            var tensor = graph.Initializer.Single(t => t.Name == p.Name);
            var values = tensor.RawData.IsEmpty ? tensor.FloatData.ToArray()
                : MemoryMarshal.Cast<byte, float>(tensor.RawData.Span).ToArray();
            return new Parameter(p.Name, p.Gradient,
                tensor.Dims.Select(x => checked((int)x)).ToArray(), values);
        }).ToArray();

        var stepsFile = Path.Combine(root, "steps.json");
        if (File.Exists(stepsFile))
        {
            using var steps = JsonDocument.Parse(File.ReadAllBytes(stepsFile));
            var json = steps.RootElement;
            if (json.GetProperty("learningRate").GetDecimal() != .02m || json.GetProperty("batchSize").GetInt32() != 4 ||
                artifacts.Parameters.Any(p => json.GetProperty("parameters").GetProperty(p.Name).GetString() != p.Parameter))
                throw new InvalidDataException("A PyTorch reference belongs to a different training plan.");
            Reference = json.GetProperty("steps").EnumerateArray().Select(step =>
            {
                float[] Vector(string name) => Parameters.SelectMany(p =>
                    Flatten(step.GetProperty(name).GetProperty(p.Name))).ToArray();
                return new ReferenceStep(step.GetProperty("loss").GetDouble(), Vector("before"),
                    Vector("gradients"), Vector("after"));
            }).ToArray();
        }

        byte[] Read(string name) => File.ReadAllBytes(Path.Combine(directory, name));

        static IEnumerable<float> Flatten(JsonElement value) => value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().SelectMany(Flatten) : [value.GetSingle()];

        static NamedOnnxValue ArrayFile(string folder, string name)
        {
            if (name != Path.GetFileName(name)) throw new InvalidDataException("Expected a local array name.");
            return NumpyTensor.Decode(name, File.ReadAllBytes(Path.Combine(folder, name + ".npy")));
        }
    }

    internal IReadOnlyDictionary<string, float[]> Evaluate(InferenceSession session)
    {
        var parameters = Parameters.Select(p =>
            NamedOnnxValue.CreateFromTensor(p.Name, new DenseTensor<float>(p.Values, p.Shape)));
        using var output = session.Run(Inputs.Concat(Targets).Concat(parameters).ToArray());
        return output.ToDictionary(x => x.Name, x => x.AsTensor<float>().ToArray());
    }
}
