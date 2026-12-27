using System.Security.Cryptography;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class SgdContributionTests
{
    private static readonly string[] Names = ["loss", "grad"];
    private static readonly Guid Job = Guid.NewGuid();
    private static readonly SgdMicroBatchDto Batch = new(Guid.NewGuid(), 7, new string('A', 64), 512, []);

    private static OnnxInferenceOutput[] Values(float value) =>
        [new("grad", "float32", [2], new float[] { -value, value * 2 }),
         new("loss", "float32", [], new float[] { value })];

    private static byte[] Pack(int rank, float value)
    {
        var item = new GradientContribution(Batch, rank, 3, Names, Values(value)).Pack(default);
        return TensorCodec.Encode(item.Data!, item.Dimensions!, 512);
    }

    private static SgdContributionDto Ref(byte[] bytes)
    {
        Guid id = Guid.NewGuid();
        return new(id, ArtifactReference.Create(Job, id, TaskUploadFileType.Output, SgdMicroBatchDto.Output, "igt"),
            Convert.ToHexString(SHA256.HashData(bytes)));
    }

    [Fact]
    public async Task OrderIsByParameterNameAndEachRowHasEqualWeight()
    {
        byte[][] data = [Pack(0, -4), Pack(1, 2)];
        var group = Batch with { Prior = data.Select(Ref).ToArray() };
        var local = Values(6);
        int next = 0;
        var accumulator = new GradientContribution(group, 2, 3, Names, local);
        await accumulator.MergeAsync(Job, (address, bytes, _) =>
        {
            Assert.Equal(group.Prior[next].FileUrl, address);
            Assert.Equal(data[next].Length, bytes);
            return Task.FromResult(data[next++]);
        }, default);
        // 2, 2 and 3 rows. An unweighted average of the three ranks would be 4/3.
        Assert.Equal(2, next);
        Assert.Equal(new float[] { 2 }, Assert.IsType<float[]>(local[1].Data));
        Assert.Equal(new float[] { -2, 4 }, Assert.IsType<float[]>(local[0].Data));
        Assert.Throws<InvalidDataException>(() => accumulator.Pack(default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            accumulator.MergeAsync(Job, (_, _, _) => throw new InvalidOperationException(), default));
    }

    [Fact]
    public async Task InvalidLastLocalElementKeepsEveryPortUnchanged()
    {
        byte[][] data = [Pack(0, 3), Pack(1, 4)];
        var local = Values(9);
        Assert.IsType<float[]>(local[0].Data)[1] = float.NaN;
        var group = Batch with { Prior = data.Select(Ref).ToArray() };
        var accumulator = new GradientContribution(group, 2, 3, Names, local);
        int next = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            accumulator.MergeAsync(Job, (_, _, _) => Task.FromResult(data[next++]), default));
        Assert.Equal(9f, Assert.IsType<float[]>(local[1].Data)[0]);
        Assert.Equal(-9f, Assert.IsType<float[]>(local[0].Data)[0]);
    }

    [Theory]
    [InlineData("job")]
    [InlineData("rank")]
    [InlineData("size")]
    [InlineData("version")]
    [InlineData("checksum")]
    [InlineData("layout")]
    [InlineData("duplicate")]
    [InlineData("nonfinite")]
    public async Task RejectsInvalidContributionBeforeUpdatingParameters(string reason)
    {
        byte[][] data = [Pack(0, 3), Pack(1, 4)];
        if (reason == "rank") data[1] = Pack(0, 4);
        if (reason == "size") data[1] = data[1][..^4];
        if (reason == "nonfinite") BitConverter.GetBytes(float.NaN).CopyTo(data[1], data[1].Length - 4);
        var group = Batch with { Prior = data.Select(Ref).ToArray() };
        if (reason == "duplicate") group.Prior[1] = group.Prior[0];
        if (reason == "version") group = group with { Version = new string('B', 64) };
        if (reason == "checksum") data[1][^1] ^= 1;
        var local = Values(9);
        if (reason == "layout") local[0] = local[0] with { Dimensions = [1, 2] };
        int next = 0;
        var accumulator = new GradientContribution(group, 2, 3, Names, local);
        await Assert.ThrowsAsync<InvalidDataException>(() => accumulator.MergeAsync(
            reason == "job" ? Guid.NewGuid() : Job, (_, _, _) => Task.FromResult(data[next++]), default));
        Assert.Equal(new float[] { 9 }, Assert.IsType<float[]>(local[1].Data));
        Assert.Equal(new float[] { -9, 18 }, Assert.IsType<float[]>(local[0].Data));
        if (reason is "duplicate" or "job") Assert.Equal(0, next);
    }

    [Fact]
    public void TheOptimizerRequiresBothResourcesOnOneEligibleDevice()
    {
        StageCapacityDto[] candidates =
        [
            new(1L << 30, 2L << 30) { OptimizerMemoryBytes = 0, OptimizerDiskBytes = 1L << 30 },
            new(1L << 30, 2L << 30) { OptimizerMemoryBytes = 256 << 20, OptimizerDiskBytes = 0 }
        ];
        Assert.Throws<InvalidOperationException>(() => StageBudget.VerifyOffers(candidates));
        candidates[1] = candidates[1] with { OptimizerDiskBytes = 256 << 20 };
        var budget = new StageBudget(0, candidates);
        Assert.Equal(2, budget.Eligible(300 << 20, 1 << 20));
        Assert.Equal(0, budget.Eligible(300 << 20, 1 << 20, terminal: true));
        Assert.Equal(1, budget.Eligible(192 << 20, 1 << 20, terminal: true));
        Assert.Equal(0, budget.Eligible(192 << 20, 141 << 20, terminal: true));
        candidates[1] = candidates[1] with { OptimizerMemoryBytes = 2L << 30 };
        Assert.Throws<ArgumentException>(() => StageBudget.VerifyOffers(candidates));
    }

    [Fact]
    public void BudgetAndFiniteChecksRunOnTheProducer()
    {
        Assert.Throws<InvalidDataException>(() =>
            new GradientContribution(Batch with { MaxBytes = 100 }, 0, 3, Names, Values(5)));
        Assert.Throws<InvalidDataException>(() =>
            new GradientContribution(Batch, 0, 3, Names, Values(float.PositiveInfinity)).Pack(default));
    }
}
