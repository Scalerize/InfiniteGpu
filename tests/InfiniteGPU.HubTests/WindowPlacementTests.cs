using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class WindowPlacementTests
{
    private static PipelineLayout Layout(BlockFootprint[] costs, bool projected) =>
        new(new(PipelineFamily.Encoder, costs.Length - 2, 32, 96, 4, 1024), costs, default, 1)
        { ProjectsWindows = projected };

    private static PipelineDevice Pc(long ram, long disk) => new(Guid.NewGuid(), ram, disk, 1, 100, 1, false);

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 3)]
    public void ShortensAnOverloadedParallelRangeWithoutAddingAnyStage(bool projected, int stages)
    {
        BlockFootprint[] costs = [new(10, 10), new(12, 12), new(16, 16), new(20, 20)];
        if (!projected) costs = [.. costs, new(10, 10)];
        var layout = Layout(costs, projected);
        var planner = new DevicePlanner(layout, 2, new long[costs.Length], [Pc(100, 100), Pc(41, 52)], 8, 1);
        DeviceStage[] Solve(int search, Func<int, long?>? transfer = null) =>
            planner.PlanWithTiles(0, stages, stages, 2, new(8, 1, 32), _ => new long[costs.Length],
                transfer, search).Stages;

        var baseline = Solve(0);
        Assert.Equal(1, baseline[0].Stage.Range.Count);
        Assert.Equal(100, baseline[1].MemoryLimit);
        var best = Solve(65536);
        Assert.Equal(stages, best.Length);
        Assert.Equal(2, best[0].Stage.Range.Count);
        Assert.Equal(new LayerRange(2, 2), best[1].Stage.Range);
        Assert.Equal(41, best[1].MemoryLimit);
        Assert.Equal(39, best[1].Stage.MemoryBytes);
        Assert.Equal(baseline, Solve(1));
        Assert.Equal(baseline, Solve(65536, boundary => boundary == 0 || boundary == 3 ? 100 : 200));
        Assert.Equal(baseline, Solve(65536, boundary => boundary == 0 || boundary == 3 ? 100 : null));
    }

    [Fact]
    public void ProjectedTailUsesBothMemoryAndDiskForEachCopy()
    {
        var layout = Layout([new(8, 10), new(7, 18), new(15, 13)], true);
        PipelineDevice[] pcs = [Pc(128, 128), Pc(41, 40), Pc(32, 39)];
        var planner = new DevicePlanner(layout, 10, [2, 7, 1], pcs, 8, 0);
        var result = planner.Plan(0, 2, 2, 3);
        Assert.Equal(2, result.Length);
        Assert.Equal(1, result[0].Stage.Range.Count);
        Assert.Equal(40, result[1].Stage.MemoryBytes);
        Assert.Equal(41, result[1].MemoryLimit);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ComparesAllCutsAgainstIndependentEnumeration(bool projected)
    {
        var random = new Random(projected ? 1325 : 689);
        int improvements = 0;
        for (int test = 0; test < 500; test++)
        {
            int length = random.Next(4, 14), stages = random.Next(projected ? 2 : 3, length);
            int windows = random.Next(2, 15);
            var weights = Enumerable.Range(0, length)
                .Select(_ => new BlockFootprint(random.Next(1, 61), random.Next(1, 44))).ToArray();
            var scratch = Enumerable.Range(0, length).Select(_ => random.NextInt64(50)).ToArray();
            PipelineDevice[] pcs = [Pc(1200, 1000), .. Enumerable.Range(0, random.Next(1, 6))
                .Select(_ => Pc(random.Next(35, 430), random.Next(25, 390)))];
            var planner = new DevicePlanner(Layout(weights, projected), 7, scratch, pcs, 9, 17);
            DeviceStage[] Solve(int budget, Func<int, long?>? payload = null) =>
                planner.PlanWithTiles(0, stages, stages, windows, new(32, 1, 16),
                    _ => scratch, payload, budget).Stages;
            var baseline = Solve(0);
            var answer = Solve(65536);
            Assert.Equal(stages, answer.Length);
            long chosen = Score(answer);
            var payload = Enumerable.Range(0, length).Select(_ => (long)random.Next(9)).ToArray();
            payload[^1] = 0;
            long Traffic(DeviceStage[] plan) => plan.Sum(p => payload[p.Stage.Range.End - 1]);
            long limit = Traffic(baseline), best = 0;
            (long Saved, long Wire) constrained = (0, long.MaxValue);
            Enumerate(0, stages, 0, 0);
            Assert.Equal(best, chosen);
            if (chosen > Score(baseline)) improvements++;

            var limited = Solve(65536, index => payload[index]);
            Assert.Equal(constrained, (Score(limited), Traffic(limited)));

            // Stopping during a dominance check must never leave a corrupted chain
            // or make a smaller budget improve on exhaustive enumeration.
            int width = length - stages + 1;
            int floor = Math.Max(length * width, (stages - 2) * width * (width + 1) / 2);
            long previousScore = Score(baseline), previousWire = limit;
            foreach (int budget in new[] { floor, floor + 1, 2 * floor, 4 * floor, 65536 })
            {
                var bounded = Solve(budget, index => payload[index]);
                long saved = Score(bounded), wire = Traffic(bounded);
                Assert.InRange(saved, previousScore, constrained.Saved);
                Assert.InRange(wire, 0, saved == previousScore ? previousWire : limit);
                (previousScore, previousWire) = (saved, wire);
            }

            long Score(DeviceStage[] result)
            {
                int cursor = 0;
                long total = 0;
                foreach (var item in result)
                {
                    Assert.Equal(cursor, item.Stage.Range.Start);
                    Assert.True(item.Stage.Range.Count > 0);
                    var info = Range(cursor, item.Stage.Range.End);
                    Assert.Equal(info.Memory, item.Stage.MemoryBytes);
                    Assert.Equal(info.Disk - 9 - (cursor == 0 ? 17 : 0), item.Stage.DownloadBytes);
                    Assert.True(item.MemoryLimit >= info.Memory);
                    Assert.True(pcs.Count(pc => pc.MemoryBytes >= item.MemoryLimit && pc.DiskBytes >= info.Disk) >= info.Copies);
                    cursor = item.Stage.Range.End;
                    total += info.Saved;
                }
                Assert.Equal(length, cursor);
                return total;
            }

            void Enumerate(int start, int left, long saved, long wire)
            {
                if (left == 1)
                {
                    saved += Range(start, length).Saved;
                    best = Math.Max(best, saved);
                    if (wire <= limit && (saved > constrained.Saved || saved == constrained.Saved && wire < constrained.Wire))
                        constrained = (saved, wire);
                    return;
                }
                for (int next = start + 1; next <= length - left + 1; next++)
                    Enumerate(next, left - 1, saved + Range(start, next).Saved, wire + payload[next - 1]);
            }

            (long Saved, int Copies, long Memory, long Disk) Range(int from, int to)
            {
                long memory = 8, disk = from == 0 ? 27 : 10, work = 0, peak = 0;
                for (int block = from; block < to; block++)
                {
                    peak = Math.Max(peak, scratch[block]);
                    memory += weights[block].Resident;
                    disk += weights[block].Transfer;
                    work += Math.Max(weights[block].Resident, weights[block].Transfer);
                }
                memory += peak;
                int copies = from == 0 || !projected && to == length ? 1 :
                    Math.Min(windows, pcs.Count(p => p.MemoryBytes >= memory && p.DiskBytes >= disk));
                int waves = (int)Math.Ceiling(windows / (double)copies);
                return ((windows - waves) * work, copies, memory, disk);
            }
        }
        Assert.True(improvements > 10);
    }
}
