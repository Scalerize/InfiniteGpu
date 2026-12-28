using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class RegionSessionTests
{
    private static Runtime.TensorRegion Graph(int size = 1, OperationKind kind = OperationKind.Neg) =>
        new([new(ScalarType.Float32, [size])], [new(new TensorOperation(kind), [0])], [1], 1024);

    [Fact]
    public void ReusesProgramWithoutReusingValuesOrSharingSessions()
    {
        var backend = OrtRegionBackend.Cpu(1);
        using var session = new OrtRegionSession(backend, 1, 4096);
        using var second = new OrtRegionSession(backend, 1, 4096);
        var runtime = new RegionRuntime([session]);
        float Evaluate(float input) => BitConverter.ToSingle(runtime.Execute(Graph(),
            [BitConverter.GetBytes(input)], default, default).Tensors[0]);
        Assert.Equal(-5f, Evaluate(5f));
        Assert.Equal(7f, Evaluate(-7f));
        Assert.Equal(1, session.CacheHits);
        using (second.Compile(Graph(), default)) { }
        Assert.Equal(0, second.CacheHits);
        using (session.Compile(Graph(2), default)) { }
        using (session.Compile(Graph(), default)) { }
        using (session.Compile(Graph(1, OperationKind.Abs), default)) { }
        Assert.Equal(1, session.CacheHits);
        Assert.Equal(1, session.CachedPrograms);
    }

    [Fact]
    public void ConcurrentLeasesAreExclusiveAndLogoutInvalidatesOutstandingLeases()
    {
        using var session = new OrtRegionSession(OrtRegionBackend.Cpu(1), 2, 4096);
        using var active = session.Compile(Graph(), default);
        using (session.Compile(Graph(), default)) { }
        Assert.Equal(0, session.CacheHits);
        Assert.Equal(1, session.CachedPrograms);
        session.Dispose();
        Assert.Equal(0, session.CachedPrograms);
        Assert.Throws<ObjectDisposedException>(() => session.Compile(Graph(), default));
        Assert.Throws<ObjectDisposedException>(() => active.Run([BitConverter.GetBytes(1f)], default));
    }

    [Fact]
    public void CancellationAndOversizedProgramsCannotPopulateCache()
    {
        using var session = new OrtRegionSession(OrtRegionBackend.Cpu(1), 2, 4096);
        using (var lease = session.Compile(Graph(), default))
            Assert.Throws<OperationCanceledException>(() => lease.Run([BitConverter.GetBytes(1f)], new(true)));
        Assert.Equal(0, session.CachedPrograms);
        using var tiny = new OrtRegionSession(OrtRegionBackend.Cpu(1), 2, 1);
        using (tiny.Compile(Graph(), default)) { }
        Assert.Equal(0, tiny.CachedPrograms);
    }

    [Fact]
    public void ReuseForecastAppliesOnlyToTheScheduledGraphThatFits()
    {
        var backend = OrtRegionBackend.Cpu(1);
        using var session = new OrtRegionSession(backend, 4, 1 << 20);
        using var tiny = new OrtRegionSession(backend, 4, 4);
        var graph = Graph();
        Assert.True(session.CanRetain(graph, default));
        Assert.False(tiny.CanRetain(graph, default));
        Assert.Equal(0, session.CachedPrograms);
        var profile = RegionCalibration.Measure([new(session, 1 << 20)], default, default, graph, 100);
        var planner = profile.CreatePlanner();
        session.Trim();
        Assert.Equal(0, session.CachedPrograms);
        long Cost(Runtime.TensorRegion program) =>
            Assert.Single(planner.Execute(program, [BitConverter.GetBytes(2f)], default, default).Placements)
                .Cost.CompilationTicks;
        long repeated = Cost(graph);
        long single = Cost(Graph());
        Assert.Equal(1 + (single - 1) / 100, repeated);
        Assert.Equal(1, session.CacheHits);
        session.Trim();
        Assert.Equal(0, session.CachedPrograms);
        var limited = RegionCalibration.Measure([new(tiny, 1 << 20)], default, default, graph, 100).CreatePlanner();
        long Estimate(Runtime.TensorRegion program) =>
            Assert.Single(limited.Execute(program, [BitConverter.GetBytes(2f)], default, default).Placements)
                .Cost.CompilationTicks;
        Assert.Equal(Estimate(graph), Estimate(Graph()));
        Assert.Equal(0, tiny.CacheHits);
    }

    [Fact]
    public void ReuseRequiresAKnownProgramAndPositiveSchedule()
    {
        RegionHardware[] devices = [new(OrtRegionBackend.Cpu(1), 1 << 20)];
        Assert.Throws<ArgumentNullException>(() =>
            RegionCalibration.Measure(devices, default, default, scheduledExecutions: 2));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RegionCalibration.Measure(devices, default, default, Graph(), 0));
        using var session = new OrtRegionSession(OrtRegionBackend.Cpu(1), 1, 4096);
        Assert.ThrowsAny<OperationCanceledException>(() => session.CanRetain(Graph(), new(true)));
        session.Dispose();
        Assert.Throws<ObjectDisposedException>(() => session.CanRetain(Graph(), default));
        Assert.Throws<ObjectDisposedException>(session.Trim);
    }
}
