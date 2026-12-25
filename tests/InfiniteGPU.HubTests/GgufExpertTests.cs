using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class GgufExpertTests
{
    [Theory]
    [InlineData("llama", GgmlType.Q4_0, false)]
    [InlineData("qwen2moe", GgmlType.Q5_0, false)]
    [InlineData("qwen3moe", GgmlType.Q8_0, false)]
    [InlineData("qwen3moe", GgmlType.MxFp4, true)]
    [InlineData("llama", GgmlType.NvFp4, true)]
    public async Task OnlyAssignedQuantizedTensorsAreRequested(string architecture, GgmlType type, bool fused)
    {
        byte[] source = GgufExpertFixture.Create(architecture, type, fused: fused);
        long end = 0;
        var header = await GgufHeader.ReadAsync(source.Length, source.Length, false,
            (offset, memory, _) =>
            {
                source.AsMemory((int)offset, memory.Length).CopyTo(memory);
                end = Math.Max(end, offset + memory.Length);
                return Task.CompletedTask;
            }, default);
        Assert.True(end <= header.DataOffset);
        var config = GgufDecoder.Bind(header);
        var geometry = Assert.IsType<ExpertGeometry>(config.Experts);
        Assert.Equal(architecture != "qwen2moe", geometry.Normalize);
        Assert.Equal(fused ? ExpertPacking.FusedGateUp : ExpertPacking.Stacked, geometry.Packing);
        Assert.Equal(1.25, geometry.Scale);
        Assert.Equal(4, geometry.Count);
        Assert.Equal(2, geometry.Selected);
        Assert.Equal(architecture == "llama", config.Storage!.AdjacentRotary);
        Assert.Equal(architecture == "qwen3moe", config.Shape.QueryKeyNorm);
        Assert.Equal(architecture == "qwen2moe", config.Shape.AttentionBias);
        var job = new Workload(64, 16, ReturnToEmbedding: true) { StreamWeights = true };
        long all = 0;
        foreach (var range in new[] { new LayerRange(0, 1), new LayerRange(1, 1) })
        {
            var wanted = WeightLayout.ForStage(config.Shape, range, true).Select(t => t.Name).ToHashSet();
            var physical = header.Tensors.Where(t => t.Name.StartsWith($"blk.{range.Start}.") ||
                t.Name == (range.Start == 0 ? "token_embd.weight" : "output_norm.weight")).ToList();
            var slices = GgufDecoder.Index(physical, "file.gguf", config, wanted);
            Assert.Equal(physical.Count, slices.Count);
            long bytes = slices.Sum(t => t.Length);
            Assert.Equal(physical.Sum(t => t.Length), bytes);
            Assert.Equal(PipelinePlanner.StoredBytes(config.Shape, job, range), bytes);
            Assert.All(slices.Where(t => t.Name.Contains(".experts.", StringComparison.Ordinal)), t =>
            {
                Assert.Equal("U8", t.DType);
                Assert.Equal(3, t.Dimensions.Length);
                Assert.Equal(geometry.Count, t.Dimensions[0]);
            });
            all += bytes;
        }
        Assert.Equal(PipelinePlanner.ModelBytes(config.Shape, 4), all);
        Assert.Equal(header.Tensors.Sum(t => t.Length), all);
    }

    [Fact]
    public async Task ImpossibleTopKRejectedBeforeWeightLoading()
    {
        byte[] data = GgufExpertFixture.Create("qwen2moe", GgmlType.Q4_0, selected: 5);
        var header = await GgufHeader.ReadAsync(data.Length, data.Length, false, (offset, memory, _) =>
        {
            data.AsMemory((int)offset, memory.Length).CopyTo(memory);
            return Task.CompletedTask;
        }, default);
        Assert.Throws<InvalidDataException>(() => GgufDecoder.Bind(header));
    }
}
