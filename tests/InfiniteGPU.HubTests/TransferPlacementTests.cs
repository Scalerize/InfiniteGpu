using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class TransferPlacementTests
{
    private const long MiB = 1 << 20;
    private static readonly PipelineNetwork Network = new(PipelineFamily.Encoder, 6, 32, 96, 4, 1024);
    private static readonly PipelineLayout Layout = new(Network,
        Enumerable.Repeat(new BlockFootprint(10, 4), 8).ToArray(), new(1, 2), 3);
    private static PipelineDevice Pc(long ram, long disk = 200) => new(Guid.NewGuid(), ram, disk, 1, 100, 1, false);
    private static readonly long[] Scratch = [2, 1, 12, 5, 1, 7, 2, 0];
    private static TiledPlan Solve(PipelineDevice[] devices, int count, Func<int, long?> bytes, long cap = MiB,
        PipelineLayout? layout = null, int windows = 3, long target = 0) =>
        new DevicePlanner(layout ?? Layout, 6, Scratch, devices, 2, 7)
            .PlanWithTiles(target, count, 8, windows, new(16, 1, 8), _ => Scratch, bytes, maximumTransfer: cap);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SkipsLargeResidualsAndKeepsOriginalBlockNumbers(bool connected)
    {
        int[] reads = new int[7];
        var result = Solve(connected ? [Pc(110), Pc(65)] : [], 4, i =>
        {
            reads[i]++;
            return i is 0 or 2 or 6 ? 791206 : 1582214;
        });
        Assert.All(reads, n => Assert.Equal(1, n));
        Assert.Equal([1, 3, 7, 8], result.Stages.Select(p => p.Stage.Range.End));
        Assert.Equal([22L, 42L, 57L, 20L], result.Stages.Select(p => p.Stage.MemoryBytes));
        Assert.Equal([9L, 13L, 21L, 9L], result.Stages.Select(p => p.Stage.DownloadBytes));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void KeepsParameterlessInputAndPoolingWithTheNearestWeight(bool connected)
    {
        var blocks = Layout.Blocks.ToArray();
        blocks[0] = blocks[6] = blocks[7] = default;
        var layout = Layout with { Blocks = blocks, Shared = new(7, 0) };
        PipelineDevice[] pcs = connected ? [Pc(110), Pc(65)] : [];
        var planner = new DevicePlanner(layout, 6, Scratch, pcs, 2, 7);
        foreach (var stages in new[]
        {
            planner.Plan(0, 8, 8, 3),
            planner.PlanWithTiles(0, 8, 8, 3, new(16, 1, 8), _ => Scratch).Stages,
            Solve(pcs, 8, _ => 75, layout: layout).Stages
        })
        {
            Assert.Equal([2, 3, 4, 5, 8], stages.Select(p => p.Stage.Range.End));
            Assert.Equal([28L, 38L, 31L, 27L, 33L], stages.Select(p => p.Stage.MemoryBytes));
            Assert.All(stages, s => Assert.Equal(7, s.Stage.DownloadBytes));
        }
        var capped = Solve(pcs, 8, i => i == 2 ? MiB + 1 : 0, layout: layout);
        Assert.Equal([2, 4, 5, 8], capped.Stages.Select(p => p.Stage.Range.End));
        Assert.Equal(48, capped.Stages[1].Stage.MemoryBytes);
    }

    [Fact]
    public void CanEliminateEveryTransferIfTheModelFitsOneDevice()
    {
        var packed = Solve([Pc(102)], 4, _ => MiB + 1);
        Assert.Equal(new BlockStage(new(0, 8), 102, 37), Assert.Single(packed.Stages).Stage);
        var rejected = Assert.Throws<StageCapacityException>(() => Solve([Pc(101)], 4, _ => MiB + 1));
        Assert.Equal(new LayerRange(0, 8), rejected.Stage.Range);
        Assert.Throws<StageCapacityException>(() => Solve([Pc(180)], 4, _ => MiB + 1, target: 101));
        Assert.Throws<StageCapacityException>(() => Solve([Pc(180, 45)], 4, _ => MiB + 1));
        Assert.Equal(4, Solve([Pc(102)], 4, _ => MiB).Stages.Length);
    }

    [Fact]
    public void UnknownPayloadDoesNotHideKnownOversizedCuts()
    {
        var result = Solve([Pc(102)], 7, i => i switch { 0 => null, 2 => MiB + 1, _ => 0 });
        Assert.Equal([1, 2, 4, 5, 6, 7, 8], result.Stages.Select(p => p.Stage.Range.End));
        Assert.Throws<ArgumentOutOfRangeException>(() => Solve([Pc(102)], 4, _ => -1));
    }

    [Fact]
    public void AdjacentTiedWeightsAreAccountedForExactlyOnce()
    {
        var tied = Layout with { Tied = new(7, 3) };
        var plan = Solve([Pc(95)], 0, _ => MiB + 1, layout: tied);
        Assert.Equal(new BlockStage(new(0, 8), 95, 34), Assert.Single(plan.Stages).Stage);
        var split = Solve([Pc(85)], 2, i => i == 2 ? 80 : MiB + 1, layout: tied);
        Assert.Equal(new BlockStage(new(0, 3), 52, 17), split.Stages[0].Stage);
        Assert.Equal(new BlockStage(new(3, 5), 67, 25), split.Stages[1].Stage);
    }

    [Fact]
    public void FeasibilityMatchesEnumerationWithHeterogeneousMemoryDiskAndInput()
    {
        var random = new Random(3120);
        for (int i = 0; i < 350; i++)
        {
            var pcs = new[] { Pc(random.Next(35, 115), random.Next(17, 47)), Pc(random.Next(35, 115), random.Next(17, 47)) };
            int mask = random.Next(0, 128);
            bool Allowed(int end) => end == 8 || (mask & 1 << (end - 1)) == 0;
            bool Fits(int first, int end)
            {
                long ram = 10L + (end - first) * 10 + Scratch[first..end].Max();
                long disk = 7L + (end - first) * 4 + (first == 0 ? 7 : 0);
                return pcs.Any(pc => pc.MemoryBytes >= ram && pc.DiskBytes >= disk);
            }

            bool Feasible(int first) => first == 8 || Enumerable.Range(first + 1, 8 - first)
                .Any(end => Allowed(end) && Fits(first, end) && Feasible(end));

            try
            {
                var plan = Solve(pcs, 0, cut => Allowed(cut + 1) ? 128 : MiB + 1);
                int at = 0;
                foreach (var placement in plan.Stages)
                {
                    Assert.Equal(at, placement.Stage.Range.Start);
                    Assert.True(Fits(at, placement.Stage.Range.End));
                    at = placement.Stage.Range.End;
                    Assert.True(Allowed(at));
                }
                Assert.Equal(8, at);
                Assert.True(Feasible(0));
            }
            catch (StageCapacityException) { Assert.False(Feasible(0)); }
        }
    }
}
