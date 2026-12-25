using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    private static byte[] GgufWithFactors(int? shortCount = 4, int? longCount = 4, int original = 6,
        int volume = -1, bool metadataOnly = false) =>
        GgufFile("phi3", gap: 32, volume: volume, metadataOnly: metadataOnly, shortFactors: shortCount, longFactors: longCount,
            metadata: new Dictionary<string, object>
            {
                ["rope.scaling.original_context_length"] = original,
                ["rope.scaling.attn_factor"] = 1.25f
            });

    private async Task<GgufArchive> OpenFactorsAsync(byte[] data)
    {
        Directory.CreateDirectory(_directory);
        string file = Path.Combine(_directory, "factors.gguf");
        await File.WriteAllBytesAsync(file, data);
        return await GgufArchive.OpenAsync(file, 100_000, default);
    }

    [Fact]
    public async Task GgufFactorPayloadsStayOnEachStageAndAreCountedOnce()
    {
        var archive = await OpenFactorsAsync(GgufWithFactors());
        var model = archive.Config.Shape;
        var scaling = Assert.IsType<RotaryScaling>(model.Scaling);
        var network = new PipelineNetwork(PipelineFamily.Causal, 4, 32, 32, 4, 32);
        Assert.Equal(32, network.Measure(archive.Tensors, 0, archive.Config).Shared.Transfer);
        Assert.True(scaling.Stored);
        Assert.Null(scaling.Factors);
        Assert.Equal(1.25, scaling.AttentionScale);
        var factors = Assert.IsType<RotaryFactors>(RotaryWeights.Read(model, archive));
        Assert.Equal(new double[] { 1, 2, 3, 4 }, factors.Short);
        Assert.Equal(new double[] { 5, 6, 7, 8 }, factors.Long);
        Assert.Equal(0.5, scaling.Frequency(model, 1, 1, false, factors));
        Assert.Equal(0.125, scaling.Frequency(model, 3, 1, true, factors));
        Assert.Throws<InvalidDataException>(() => scaling.Frequency(model, 0, 1));
        var job = new Workload(16, 8, ReturnToEmbedding: true, SourceWeightBytes: archive.Config.SourceWeightBytes)
            { PhaseWeights = true, StreamWeights = true };
        Assert.Equal(6, ContextReplay.Boundary(model, job));
        long all = archive.Tensors.Sum(t => t.Length);
        Assert.Equal(all, PipelinePlanner.ModelBytes(model, archive.Config.SourceWeightBytes));
        Assert.Equal(all + 32, PipelinePlanner.StoredBytes(model, job, new(0, 2)) +
            PipelinePlanner.StoredBytes(model, job, new(2, 2)));
        for (int i = 0; i < model.Layers; i++)
        for (int j = i + 1; j <= model.Layers; j++)
        {
            var range = new LayerRange(i, j - i);
            var expected = WeightLayout.ForStage(model, range, true).ToArray();
            Assert.Equal(2, expected.Count(t => t.Auxiliary));
            Assert.Equal(expected.Sum(t => archive.Resolve(t.Name).Length), PipelinePlanner.StoredBytes(model, job, range));
            var cost = WeightPhasePlan.Measure(model, job, range);
            long vectors = expected.Where(t => t.Dimensions.Length == 1).Sum(t => archive.Resolve(t.Name).Length);
            Assert.Equal(vectors, cost.Fixed);
            var plan = new WeightPhasePlan(new(archive.Config, job, range), cost.MinimumBytes);
            Assert.Equal(2, plan.Permanent.Count(t => RotaryWeights.Includes(t.Name)));
            Assert.Equal(cost.MinimumBytes, plan.FixedBytes + plan.LargestBytes);
        }
    }

    [Theory]
    [InlineData(4, null, 6)]
    [InlineData(null, 4, 6)]
    [InlineData(4, 3, 6)]
    [InlineData(5, 4, 6)]
    [InlineData(4, 4, 1)]
    [InlineData(4, 4, 33)]
    public async Task GgufRejectsIncompleteFactorDescriptionsDuringInspection(int? shortCount, int? longCount, int original)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => OpenFactorsAsync(GgufWithFactors(shortCount, longCount, original)));
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(0f)]
    [InlineData(-1f)]
    public async Task GgufRejectsInvalidFactorValuesBeforeExecutingAttention(float value)
    {
        var data = GgufWithFactors();
        var original = await OpenFactorsAsync(data);
        var offset = original.Resolve("rope_factors_long.weight").Offset;
        BitConverter.TryWriteBytes(data.AsSpan(checked((int)offset)), value);
        var archive = await OpenFactorsAsync(data);
        Assert.Throws<InvalidDataException>(() => RotaryWeights.Read(archive.Config.Shape, archive));
    }
}
