using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class SequenceTransferTests
{
    private const long MiB = 1 << 20;
    private const int Blocks = 12;
    private static readonly GenerationBudget Budget = new(144, 1, 16);
    private static long[] Workspace(int _) => Enumerable.Repeat(2 * MiB, Blocks).ToArray();
    private static long? Transfer(int _) => 4 * MiB;

    private static PipelineLayout Layout(bool sequential = true)
    {
        var video = new PatchVideoGeometry("encoder.", sequential ? PatchVideoAttention.Tubelets : PatchVideoAttention.Spatial,
            12, 8, sequential ? 2 : 1, 2, 2,
            512, 2048, 8, Blocks - 2, 0) { Grid = sequential ? new(0, 0, 0) : null };
        var network = new PipelineNetwork(PipelineFamily.Vision, Blocks - 2, video.Width, video.Expansion,
            video.Heads, video.Tokens) { PatchVideo = video };
        return new PipelineLayout(network, Enumerable.Repeat(new BlockFootprint(20 * MiB, 20 * MiB), Blocks).ToArray(),
            default, 0);
    }

    private static DevicePlanner Planner(int participants, int disk = 256, int capacity = 26, bool sequential = true)
    {
        var hosts = Enumerable.Range(1, participants).Select(i => new PipelineDevice(
            new(i, 0, 0, new byte[8]), capacity * MiB, disk * MiB, 10, 100, 1, false)).ToArray();
        return new(Layout(sequential), 4 * MiB, Workspace(16), hosts, 0, 0);
    }

    [Theory]
    [InlineData(26, 80, 10, 100, false, false, true)]
    [InlineData(26, 80, 10, 100, false, true, true)]
    [InlineData(26, 80, 10, 100, true, true, true)]
    [InlineData(26, 80, 10, 100, true, false, false)]
    [InlineData(26, 80, 10, 50, true, true, false)]
    [InlineData(26, 80, 1, 100, true, true, false)]
    [InlineData(26, 79, 10, 100, false, false, false)]
    [InlineData(25, 80, 10, 100, false, false, false)]
    public void RechecksSmallerWorkersAfterRelease(int memory, int disk, double bandwidth, double link,
        bool primaryCached, bool secondaryCached, bool shared)
    {
        PipelineDevice large = new(new(1, 0, 0, new byte[8]), 86 * MiB, 256 * MiB, 10, 100, 1, primaryCached);
        PipelineDevice small = new(new(2, 0, 0, new byte[8]), memory * MiB, disk * MiB,
            bandwidth, link, 1, secondaryCached);
        var planner = new DevicePlanner(Layout(), 4 * MiB, Workspace(16), [large, small], 0, 0);
        TiledPlan Plan(Func<int, long?> transfer) => planner.PlanWithTiles(0, 3, 3, 1, Budget, Workspace, transfer);
        var prior = Plan(_ => null);
        var current = Plan(Transfer);
        Assert.All(prior.Stages, s => Assert.Equal(large.Id, s.PreferredDevice));
        Assert.Equal(prior.Stages.Select(s => s.Stage), current.Stages.Select(s => s.Stage));
        Assert.Equal(shared, current.Stages.Any(s => s.PreferredDevice == small.Id));
        foreach (var placement in current.Stages)
        {
            Assert.Equal(26 * MiB, placement.Stage.MemoryBytes);
            Assert.Equal(80 * MiB, placement.Stage.DownloadBytes);
            Assert.Equal(placement.PreferredDevice == large.Id ? large.MemoryBytes : small.MemoryBytes,
                placement.MemoryLimit);
        }
        var before = planner.Estimate(prior, 144, Transfer)!.Value;
        var after = planner.Estimate(current, 144, Transfer)!.Value;
        Assert.Equal(before.Transferred, after.Transferred);
        Assert.True(after.Seconds <= before.Seconds);
        Assert.True(after.UncachedBytes <= before.UncachedBytes);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(4, 4)]
    [InlineData(12, 12)]
    public void ReusesOnlyReleasedWeightsWithoutDroppingAWorker(int participants, int expected)
    {
        var planner = Planner(participants);
        var direct = planner.PlanWithTiles(0, 0, Blocks, 1, Budget, Workspace);
        var selected = planner.PlanWithTiles(0, 0, Blocks, 1, Budget, Workspace, Transfer);
        Assert.Equal(Blocks, direct.Stages.Length);
        Assert.Equal(expected, selected.Stages.Length);
        Assert.Equal(16, selected.PrefillChunkTokens);
        Assert.Equal(participants, selected.Stages.Select(s => s.PreferredDevice).Distinct().Count());
        Assert.All(selected.Stages, s => Assert.Equal(26 * MiB, s.Stage.MemoryBytes));
        Assert.Equal(240 * MiB, selected.Stages.Sum(s => s.Stage.DownloadBytes));
        var a = planner.Estimate(direct, 144, Transfer)!.Value;
        var b = planner.Estimate(selected, 144, Transfer)!.Value;
        Assert.Equal((expected - 1) * 4 * MiB, b.Transferred);
        Assert.Equal(expected < Blocks, b.Seconds < a.Seconds);
    }

    [Fact]
    public void ReleasableVideoLayersExcludeRepeatedFramePasses()
    {
        foreach (var attention in Enum.GetValues<PatchVideoAttention>())
        {
            var video = new PatchVideoGeometry("encoder.", attention, 12, 8, 1, 2, 2,
                512, 2048, 8, Blocks - 2, 0);
            video.Validate();
            var network = new PipelineNetwork(PipelineFamily.Vision, video.Layers, video.Width, video.Expansion,
                video.Heads, video.Tokens) { PatchVideo = video };
            if (video.Independent) Assert.Empty(network.SequentialWeights());
            else Assert.Equal(new LayerRange(0, video.Blocks), Assert.Single(network.SequentialWeights()).Range);
        }
    }

    [Fact]
    public void HonorsDiskExplicitCutsUnknownPayloadAndIndependentWindows()
    {
        var planner = Planner(2);
        Assert.Equal(Blocks, Planner(2, disk: 20).PlanWithTiles(0, 0, Blocks, 1, Budget, Workspace, Transfer).Stages.Length);
        Assert.Equal(Blocks, Planner(2, sequential: false).PlanWithTiles(0, 0, Blocks, 1, Budget, Workspace, Transfer).Stages.Length);
        Assert.Equal(Blocks, planner.PlanWithTiles(0, Blocks, Blocks, 1, Budget, Workspace, Transfer).Stages.Length);
        Assert.Equal(Blocks, planner.PlanWithTiles(0, 0, Blocks, 1, Budget, Workspace, _ => null).Stages.Length);
        Assert.Equal(Blocks, planner.PlanWithTiles(0, 0, Blocks, 1, Budget, Workspace, i => i == 5 ? 0 : Transfer(i)).Stages.Length);
        Assert.Equal(Blocks, planner.PlanWithTiles(0, 0, Blocks, 2, Budget, Workspace, Transfer, 0).Stages.Length);
        Assert.Single(Planner(2, capacity: 256).PlanWithTiles(0, 0, Blocks, 1, Budget, Workspace, Transfer).Stages);
    }
}
