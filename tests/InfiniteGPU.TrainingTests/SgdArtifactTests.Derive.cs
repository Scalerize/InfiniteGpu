using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.TrainingTests.TrainingSuite;

namespace InfiniteGPU.TrainingTests;

internal static partial class SgdArtifactTests
{
    internal static async Task DeriveAsync(string fixtures)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        using var clients = new TrainingClients(3);
        foreach (var name in new[] { "sgd-onnx-gradients-v3", "sgd-onnx-classification-v3", "sgd-onnx-scalar-v3" })
        {
            string root = Path.Combine(fixtures, name);
            byte[] model = File.ReadAllBytes(Path.Combine(root, "model.onnx"));
            byte[] options = File.ReadAllBytes(Path.Combine(root, "request.json"));
            using var request = JsonDocument.Parse(options);
            var training = request.RootElement.GetProperty("training");
            var objective = training.TryGetProperty("objective", out var selected)
                ? selected.Deserialize<LossObjective>(JsonSerializerOptions.Web)!
                : new LossObjective("loss", training.GetProperty("loss").GetString(), null);
            string[] parameters = training.GetProperty("parameters").Deserialize<string[]>()!;
            string[] inputs = training.GetProperty("inputs").Deserialize<string[]>()!;
            DifferentiatedProgram Generate(CancellationToken token) =>
                OnnxDifferentiation.Derive(model, objective, parameters, inputs, options, 32 << 20, token);

            var program = Generate(limit.Token);
            var repeated = Generate(limit.Token);
            Check(repeated.Graph.AsSpan().SequenceEqual(program.Graph) && repeated.Manifest.AsSpan().SequenceEqual(program.Manifest),
                "C# derivative must be reproducible.");
            var proof = CaptureManifest.Verify(program.Manifest, program.Graph);
            proof.VerifyRequest(options);
            Check(proof.Source.Sha256 == Convert.ToHexStringLower(SHA256.HashData(model)), "The selected source must be bound.");
            Check(proof.TrainingArtifacts == null, "The derivative must not depend on prebuilt training artifacts.");
            var data = new SgdFixture(root, program.Graph, program.Manifest, compile: true);
            Console.WriteLine($"Testing the C# derivative, checkpoint and optimizer for {name}.");
            await VerifyAsync(data, clients, limit.Token);
            bool cancelled = false;
            try { Generate(new CancellationToken(canceled: true)); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled, "A cancelled import must not generate a graph.");
        }
        Console.WriteLine($"PASS 3 independent C# differentiations, {clients.Starts} isolated workers and {clients.Reuses} reused sessions.");
    }
}
