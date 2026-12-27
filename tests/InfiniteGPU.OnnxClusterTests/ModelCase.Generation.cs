using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.PartitionTests;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial record ModelCase
{
    internal static async Task<ModelCase> GenerationAsync(string fixtures, string sample, CancellationToken token)
    {
        string root = Path.Combine(fixtures, sample);
        var graph = await File.ReadAllBytesAsync(Path.Combine(root, "out", "model.onnx"), token);
        var proof = await File.ReadAllBytesAsync(Path.Combine(root, "out", "manifest.json"), token);
        var manifest = CaptureManifest.Verify(proof, graph);
        manifest.VerifyRequest(await File.ReadAllBytesAsync(Path.Combine(root, "request.json"), token));
        var initial = ProcessorFixture.Inputs(root, manifest);
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-ClusterGeneration-");
        try
        {
            using var fixture = await ProcessorFixture.OpenAsync(root, temp, manifest, token);
            var snapshot = await fixture.SnapshotAsync(token);
            await fixture.VerifyGenerationRequestAsync(snapshot, manifest, initial, root, token);
            var (header, pinned) = ProcessorFixture.Bind(snapshot, graph, proof, token);
            graph = await fixture.MaterializeAsync(temp, header, pinned, token);
        }
        finally { temp.Delete(true); }

        var inputs = ProcessorFixture.GenerationInputs(initial);
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(graph, options);
        using var result = session.Run(inputs);
        var outputs = result.ToDictionary(v => v.Name, v => v.AsTensor<long>());
        int oracleRows = ProcessorFixture.VerifyGeneration(root, inputs, outputs);
        Console.WriteLine($"Verified generation reference, model={sample}, torchRows={oracleRows}, ortRows={ProcessorFixture.Rows}.");
        return new(sample, graph, InputFiles(inputs), outputs.ToDictionary(p => p.Key, p =>
            new Reference(p.Value.Dimensions.ToArray(), p.Value.ToArray())), ArchitectureFixture.Batches);
    }
}
