using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class WeightLifetimeTests
{
    private const long MiB = 1L << 20;
    private static readonly SpatialGeneration Model = new(
        new(4, 4, 2, 8, 1, 2, 0, [0]), 16, new(8192, 32, 16, 5, 16, 2, 6, 1, 0, 0, 0, 0, 1, 0, false), new());
    private static readonly int First = Model.Image.Blocks + 1;
    private static readonly int Last = Model.DecoderStart - 1;
    private static readonly int Volume = Model.DecoderStart + Model.Decoder.VoxelBlocks;
    private static readonly int Points = Model.DecoderStart + Model.Decoder.PointStart;

    private static PipelineLayout Layout()
    {
        Model.Validate();
        var network = new PipelineNetwork(PipelineFamily.Spatial, Model.Blocks - 2, 16, 32, 2, 8197) { Spatial = Model };
        var weights = Enumerable.Range(0, Model.Blocks).Select(i =>
            i >= First && i < Last ? new BlockFootprint(20 * MiB, 20 * MiB) : new(MiB, MiB)).ToArray();
        return new(network, weights, default, 0);
    }

    private static long[] Workspace(int _) => Enumerable.Repeat(2 * MiB, Model.Blocks).ToArray();

    private static DevicePlanner Planner(PipelineLayout layout, long memory, long disk)
    {
        PipelineDevice Device() => new(Guid.NewGuid(), memory * MiB, disk * MiB, 10, 100, 1, false);
        return new(layout, 4 * MiB, Workspace(32), [Device(), Device()], 2 * MiB, 3 * MiB);
    }

    private static void Check(PipelineLayout layout, DeviceStage[] result, long memory, long disk)
    {
        long Total(int first, int end) => layout.Blocks[first..end].Sum(b => b.Resident);
        int next = 0;
        foreach (var placement in result)
        {
            var stage = placement.Stage;
            int a = stage.Range.Start, b = stage.Range.End;
            Assert.Equal(next, a);
            Assert.True(b > a);
            long resident = 0;
            for (int i = a; i < Math.Min(b, Model.DecoderStart); ++i)
                resident = Math.Max(resident, layout.Blocks[i].Resident);
            foreach ((int left, int end) in new[] { (Model.DecoderStart, Volume), (Volume, Points), (Points, Model.Blocks) })
                if (left < b && end > a) resident = Math.Max(resident, Total(Math.Max(a, left), Math.Min(b, end)));
            Assert.Equal(6 * MiB + resident, stage.MemoryBytes);
            Assert.Equal(layout.Blocks[a..b].Sum(w => w.Transfer), stage.DownloadBytes);
            Assert.True(stage.DownloadBytes + (a == 0 ? 5 : 2) * MiB <= disk * MiB);
            Assert.True(stage.MemoryBytes <= memory * MiB);
            Assert.Equal(0, placement.StreamFromBytes);
            next = b;
        }
        Assert.Equal(Model.Blocks, next);
        Assert.Equal(2, result.Select(stage => stage.PreferredDevice).Distinct().Count());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(32)]
    public void RetainsFeasibleCutsAndAllBytesOnDisk(int tile)
    {
        var layout = Layout();
        var planner = Planner(layout, 66, 128);
        var old = planner.Plan(0, 0, 64, 1);
        var current = planner.PlanWithTiles(0, 0, 64, 1, new(8197, 1, tile), Workspace).Stages;
        Check(layout, current, 66, 128);
        Assert.Equal(old.Length, current.Length);
        Assert.Contains(current, s => s.Stage.MemoryBytes < s.Stage.DownloadBytes);
        for (int i = 0; i < old.Length; ++i)
        {
            Assert.Equal(old[i].PreferredDevice, current[i].PreferredDevice);
            Assert.Equal(old[i].Stage.Range, current[i].Stage.Range);
            Assert.Equal(old[i].Stage.DownloadBytes, current[i].Stage.DownloadBytes);
        }
    }

    [Fact]
    public void RetriesAgainstTruePeakOnlyWhenASplitExceedsTheStageLimit()
    {
        var layout = Layout();
        var planner = Planner(layout, 26, 62);
        Assert.Throws<StageLimitException>(() => planner.Plan(0, 0, 3, 1));
        var plan = planner.PlanWithTiles(0, 0, 3, 1, new(8197, 1, 32), Workspace);
        Check(layout, plan.Stages, 26, 62);
        Assert.Equal(3, plan.Stages.Length);
        Assert.Equal(32, plan.PrefillChunkTokens);
        Assert.Equal(60 * MiB, plan.Stages.Max(s => s.Stage.DownloadBytes));
    }

    [Fact]
    public void DoesNotDiscountAnUnreleasedMappingOrOvercommitTheDisk()
    {
        var layout = Layout();
        var planner = Planner(layout, 26, 61);
        Assert.Throws<StageLimitException>(() => planner.PlanWithTiles(0, 0, 3, 1, new(8197, 1, 32), Workspace));
        var shared = Planner(layout with { Shared = new(1, 1) }, 28, 128);
        Assert.Throws<StageLimitException>(() => shared.PlanWithTiles(0, 0, 5, 1, new(8197, 1, 32), Workspace));
        var mixed = Planner(layout, 26, 256);
        Assert.Throws<StageLimitException>(() => mixed.PlanWithTiles(0, 0, 1, 1, new(8197, 1, 32), Workspace));
    }

    [Fact]
    public void TheVolumeAndPointPeakIsTakenAcrossComponentsOnly()
    {
        var layout = Layout();
        var section = layout.Network.SequentialWeights().Single(s => s.Contains(Volume));
        long Resident(int a, int b)
        {
            var cursor = new WeightSequence.Cursor(section);
            BlockFootprint cost = default;
            for (int i = a; i < b; ++i) cost = cursor.Include(i, layout.Blocks[i]);
            Assert.Equal(layout.Blocks[a..b].Sum(w => w.Transfer), cost.Transfer);
            return cost.Resident;
        }
        Assert.Equal((Points - Volume) * MiB, Resident(Volume, Model.Blocks));
        Assert.Equal((Points - Volume) * MiB, Resident(Volume - 1, Model.Blocks));
        Assert.Equal(20 * MiB, Resident(First, Model.Blocks));
        Assert.Equal(20 * MiB, Resident(0, Model.Blocks));
        Assert.Equal((Model.Blocks - Points) * MiB, Resident(Points - 1, Model.Blocks));
        Assert.Equal(3 * MiB, Resident(Volume, Volume + 3));
        Assert.Equal(3 * MiB, Resident(Points, Points + 3));
    }

    [Fact]
    public void OneStageRetainsTheOriginalMapping()
    {
        var layout = Layout();
        var plan = Planner(layout, 512, 512).PlanWithTiles(0, 0, 32, 1, new(8197, 1, 32), Workspace);
        var only = Assert.Single(plan.Stages);
        Assert.Equal(6 * MiB + layout.Blocks.Sum(w => w.Resident), only.Stage.MemoryBytes);
    }
}
