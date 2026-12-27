using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class BridgeParityTests
{
    private static async Task<(string Root, byte[] Model, NamedOnnxValue[] Inputs)> LoadProcessorAsync(string sample)
    {
        string root = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, sample);
        var graph = await File.ReadAllBytesAsync(Path.Combine(root, "out", "model.onnx"));
        var proof = await File.ReadAllBytesAsync(Path.Combine(root, "out", "manifest.json"));
        var manifest = CaptureManifest.Verify(proof, graph);
        var initial = ProcessorFixture.Inputs(root, manifest);
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Processor-");
        try { return (root, await ProcessorAsync(root, temp, graph, proof, manifest, initial), initial); }
        finally { temp.Delete(true); }
    }

    [BridgeTheory]
    [InlineData("processor-clip")]
    [InlineData("processor-clap")]
    public async Task CrossSampleSimilarityKeepsTheWholeCartesianProduct(string sample)
    {
        var (root, model, initial) = await LoadProcessorAsync(sample);
        string directory = Path.Combine(root, "cases", "batch4");
        var inputs = initial.Select(item => NumpyTensor.DecodeOwned(item.Name,
            File.ReadAllBytes(Path.Combine(directory, item.Name + ".npy")))).ToArray();
        var expected = Directory.GetFiles(Path.Combine(directory, "expected"), "*.npy")
            .ToDictionary(file => Path.GetFileNameWithoutExtension(file),
                file => NumpyTensor.DecodeOwned("expected", File.ReadAllBytes(file)).AsTensor<float>());
        Assert.Contains("logits_per_text", expected.Keys);
        Assert.Equal([4, 4], expected["logits_per_text"].Dimensions.ToArray());

        // Independent row shards would lose every off-diagonal block. Neither
        // a symbolic dimension nor two equal input sizes justifies that cut.
        foreach (int batches in new[] { 2, 3 })
            Assert.Throws<NotSupportedException>(() => Compiler.CompileSource(model, inputs, 1 << 28,
                null, 2, default, batches, AttentionTests.Devices, null, canReplicateInputs: true).ToArray());
        foreach (bool tensor in new[] { false, true })
        {
            var stages = Compiler.CompileSource(model, inputs, 1 << 28, null, 2, default, 1,
                AttentionTests.Devices, null, tensorParallel: tensor).ToArray();
            if (tensor) Assert.Contains(stages, stage => stage.PredecessorIndices.Count > 1);
            else Assert.Equal(2, stages.Length);
            var result = Inference.Compare(model, stages, inputs, tolerance: 2e-5f);
            Assert.Equal(expected.Keys.Order(), result.Keys.Order());
            foreach (var (name, value) in result)
            {
                var computed = value.AsTensor<float>();
                var reference = expected[name];
                Assert.Equal(reference.Dimensions.ToArray(), computed.Dimensions.ToArray());
                float maximum = 0;
                foreach (var (actual, target) in computed.Zip(reference))
                {
                    float error = Math.Abs(actual - target);
                    Assert.InRange(error, 0, 1e-5f * (1 + Math.Abs(target)));
                    maximum = Math.Max(maximum, error);
                }
                log.WriteLine($"{sample}/{name} tensor={tensor} stages={stages.Length} maxAbsError={maximum:G6}");
            }
        }
    }
}
