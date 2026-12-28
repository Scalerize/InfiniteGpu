using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class RegionDelegationTests
{
    private static Region Logical(RegionPhase phase) => new Region([new(ScalarType.Float32, [1])],
        [new(new TensorOperation(OperationKind.Neg), [0])], [1], 256) { Phase = phase };

    [Theory]
    [InlineData(RunTarget.Network, "/api/tasks")]
    [InlineData(RunTarget.Personal, "/api/personal/tasks")]
    [InlineData(RunTarget.Mixed, "/api/mixed/tasks")]
    public async Task LogicalPhasesShareACeilingButNotCachedState(RunTarget target, string path)
    {
        using var worker = new Scheduler(target, path) { Selected = Processor.Cpu, Scenario = "retry" };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var limits = new RegionQuoteRequest(2, 4096, 60, Scope) { TrainingPhases = true };
        var offer = await api.QuoteAsync(target, limits, default);
        var progress = new List<RegionProgress>();
        await using var session = offer.Accept(Scope, target, 0, 2, progress.Add, default);
        foreach (var phase in new[] { RegionPhase.Forward, RegionPhase.Backward })
        {
            var region = Logical(phase);
            Assert.Equal(phase, PortableRoundTrip.Check(region).Phase);
            var result = session.Execute(region, [BitConverter.GetBytes(2f)], session.Policy, default);
            Assert.Equal(-2f, BitConverter.ToSingle(Assert.Single(result.Tensors)));
        }
        Assert.Equal(new[] { "forward", "backward" }, worker.Phases);
        Assert.Equal(2, worker.Histories);
        Assert.Equal(2, worker.Receipts);
        Assert.Equal(2, worker.Downloads);
        Assert.Equal(2, worker.Sources.Count);
        Assert.NotEqual(worker.Sources[0].Graph, worker.Sources[1].Graph);
        Assert.NotEqual(worker.Sources[0].Inputs[0], worker.Sources[1].Inputs[0]);
        Assert.Equal(worker.Transferred, progress[^1].ReservedBytes);
        Assert.Throws<RegionLimitException>(() => session.Execute(Logical(RegionPhase.Forward),
            [BitConverter.GetBytes(2f)], session.Policy, default));
    }

    [Theory]
    [InlineData(false, RegionPhase.Forward)]
    [InlineData(false, RegionPhase.Backward)]
    [InlineData(true, RegionPhase.Inference)]
    [InlineData(true, RegionPhase.Backward)]
    public async Task RejectUnauthorizedFirstPhaseBeforeUpload(bool training, RegionPhase phase)
    {
        using var worker = new Scheduler(RunTarget.Network, "/api/tasks") { Selected = Processor.Cpu };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Network, new(2, 4096, 60, Scope)
            { TrainingPhases = training }, default);
        await using var session = offer.Accept(Scope, RunTarget.Network, 0, 2, _ => Assert.Fail(), default);
        Assert.Throws<NotSupportedException>(() => session.Execute(Logical(phase), [BitConverter.GetBytes(1f)],
            session.Policy, default));
        Assert.Equal(0, worker.Uploads);
        Assert.Empty(worker.Submissions);
    }

    [Theory]
    [InlineData("wrong-phase")]
    [InlineData("missing-phase")]
    public async Task RejectUnconfirmedLogicalPhaseBeforeResults(string scenario)
    {
        using var worker = new Scheduler(RunTarget.Network, "/api/tasks") { Selected = Processor.Cpu, Scenario = scenario };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Network, new(2, 4096, 60, Scope)
            { TrainingPhases = true }, default);
        await using var session = offer.Accept(Scope, RunTarget.Network, 0, 2, _ => Assert.Fail(), default);
        Assert.Throws<InvalidDataException>(() => session.Execute(Logical(RegionPhase.Forward),
            [BitConverter.GetBytes(1f)], session.Policy, default));
        Assert.Single(worker.Submissions);
        Assert.Equal(0, worker.Downloads);
    }

    [Fact]
    public async Task RejectTrainingOnAnOlderScheduler()
    {
        using var worker = new Scheduler(RunTarget.Network, "/api/tasks")
        {
            Selected = Processor.Cpu, Quote = offer => offer with { TrainingPhases = false }
        };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var limits = new RegionQuoteRequest(2, 4096, 60, Scope) { TrainingPhases = true };
        await Assert.ThrowsAsync<InvalidDataException>(() => api.QuoteAsync(RunTarget.Network, limits, default));
        Assert.Equal(0, worker.Uploads);
    }
}
