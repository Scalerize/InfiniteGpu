using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.TrainingTests;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class SgdMicroBatchTests
{
    private const string NovelRoot = "INFINITEGPU_NOVEL_FIXTURES";

    private sealed class NovelFactAttribute : FactAttribute
    {
        public NovelFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(NovelRoot)))
                Skip = "Create a new sample via tools/model_bridge/tests/novel_programs.py.";
        }
    }

    [NovelFact]
    public async Task NovelProgramsKeepSemanticsAcrossFormatsPartitionsAndFourUpdates()
    {
        var root = Environment.GetEnvironmentVariable(NovelRoot)!;
        using var proof = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "verified.json")));
        string weights = proof.RootElement.GetProperty("weights").GetString()!;
        log.WriteLine($"Novel seed={proof.RootElement.GetProperty("seed").GetInt64()}.");
        var predictions = new List<float[]>();
        for (int variant = 0; variant < 2; ++variant)
        {
            var results = new List<float[]>();
            foreach (string kind in new[] { "module", "onnx" })
            {
                string sample = $"{kind}-{variant}";
                var path = Path.Combine(root, sample);
                var fixture = new SgdFixture(path);
                Assert.Equal(4, fixture.Reference.Length);
                var graph = await File.ReadAllBytesAsync(kind == "onnx"
                    ? Path.Combine(path, "model.onnx") : Path.Combine(path, "inference", "model.onnx"));
                if (kind == "module")
                {
                    Assert.Equal(weights, Convert.ToHexStringLower(SHA256.HashData(
                        await File.ReadAllBytesAsync(Path.Combine(path, "state.safetensors")))));
                    var manifest = CaptureManifest.Verify(
                        await File.ReadAllBytesAsync(Path.Combine(path, "inference", "manifest.json")), graph);
                    Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(
                        await File.ReadAllBytesAsync(Path.Combine(path, "model.py")))), manifest.Source.Sha256);
                    manifest.RequireExportGuards();
                    var bound = ModelProto.Parser.ParseFrom(graph);
                    OnnxConstraints.Attach(bound, manifest);
                    graph = bound.ToByteArray();
                }
                var feeds = fixture.Inputs.Where(input => input.Name != "labels").ToArray();
                Assert.Equal(2, feeds.Length);
                float[] expected = fixture.Expected["logits"];
                foreach (bool tensor in new[] { false, true })
                {
                    var stages = Compiler.CompileSource(graph, feeds, 0, null, tensor ? 2 : 3, default,
                        3, Pcs, null, tensorParallel: tensor, canReplicateInputs: true).ToArray();
                    if (tensor) Assert.Contains(stages, stage => stage.PredecessorIndices.Count >= 2);
                    else Assert.Equal(3, stages.Length);
                    var combined = new List<float>();
                    for (int batch = 0; batch < 3; ++batch)
                    {
                        NamedOnnxValue[] part = InferenceTensors.Slice(feeds, batch, 3).ToArray();
                        var output = Inference.Compare(graph, stages, part)["logits"].AsTensor<float>();
                        combined.AddRange(output);
                    }
                    Close(expected, [.. combined]);
                    results.Add([.. combined]);
                }
                await CheckRepartitionAsync(fixture, null, sample);
            }
            foreach (float[] actual in results.Skip(1)) Close(results[0], actual);
            predictions.Add(results[0]);
        }
        // Identical weights must not erase the difference between two programs.
        Assert.Contains(predictions[0].Zip(predictions[1]), pair => Math.Abs(pair.First - pair.Second) > 1e-5f);

        static void Close(float[] reference, float[] actual)
        {
            Assert.Equal(reference.Length, actual.Length);
            for (int i = 0; i < reference.Length; ++i)
                Assert.InRange(Math.Abs(reference[i] - actual[i]), 0, 1e-5f + 2e-5f * Math.Abs(reference[i]));
        }
    }
}
