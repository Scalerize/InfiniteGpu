using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Xunit;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class RegionDelegationTests
{
    private sealed record Settlement(decimal Estimate = 0, string Maximum = "0", string? Charged = "0",
        bool Own = false, string? LineCharge = null, string Reserved = "0", bool Transfers = false,
        string Unit = "item", int Items = 1, decimal FinalEstimate = 0, string? Engine = null,
        string? PortableProfile = null, string FinalStatus = "Completed", bool WrongJob = false, bool WrongTarget = false);

    [Fact]
    public async Task ConfiguredLimitsAllowLongDynamicProgramsAndStopBeforeTheNextUpload()
    {
        const int steps = 129, passes = 129;
        using var worker = new Scheduler(RunTarget.Network, "/api/tasks") { Negations = steps };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var limits = new RegionQuoteRequest(null, 8 << 20, 120, Scope);
        var offer = await api.QuoteAsync(RunTarget.Network, limits, default);
        Assert.Equal(4096, offer.Quote.MaxCalls);
        Assert.Equal(1_048_576, offer.Quote.MaxOperations);
        var history = new List<RegionProgress>();
        Assert.Throws<InvalidOperationException>(() => offer.Accept(Scope, RunTarget.Network, 0,
            offer.Quote.MaxOperations + 1, history.Add, default));
        await using var session = offer.Accept(Scope, RunTarget.Network, 0, passes * steps, history.Add, default);
        var graph = new TensorRegion([new(ScalarType.Float32, [1])],
            [.. Enumerable.Range(0, steps).Select(i => new RegionStep(new TensorOperation(OperationKind.Neg), [i]))],
            [steps], 4096);
        for (int pass = 1; pass <= passes; pass++)
        {
            var result = session.Execute(graph, [BitConverter.GetBytes((float)pass)], Automatic, default);
            Assert.Equal(-(float)pass, BitConverter.ToSingle(Assert.Single(result.Tensors)));
            Assert.Equal(pass, result.Delegation?.Sequence);
        }
        var uploads = worker.Uploads;
        Assert.Throws<RegionLimitException>(() => session.Execute(graph, [BitConverter.GetBytes(0f)], Automatic, default));
        Assert.Equal(uploads, worker.Uploads);
        Assert.Equal(passes, worker.Calls);
        Assert.Equal(16_641, history[^1].Operations);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(3, 0)]
    [InlineData(5, 4)]
    [InlineData(RegionLimits.CallCeiling + 1, RegionLimits.OperationCeiling)]
    [InlineData(1024, RegionLimits.OperationCeiling + 1)]
    public async Task UnlimitedOrInconsistentServerQuotasFailBeforeUpload(int calls, int operations)
    {
        using var worker = new Scheduler(RunTarget.Network, "/api/tasks")
        {
            Quote = q => q with { MaxCalls = calls, MaxOperations = operations }
        };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            api.QuoteAsync(RunTarget.Network, new(null, 4096, 60, Scope), default));
        Assert.Equal(0, worker.Uploads);
        Assert.Empty(worker.Submissions);
    }

    [Fact]
    public async Task SmallerExplicitLimitsAreBindingOnTheQuoteAndOnItsConsumption()
    {
        using var worker = new Scheduler(RunTarget.Network, "/api/tasks")
        {
            Quote = q => q with { MaxOperations = 51 }
        };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            api.QuoteAsync(RunTarget.Network, new(5, 4096, 60, Scope) { MaxOperations = 50 }, default));
        Assert.Equal(0, worker.Uploads);
        Assert.Empty(worker.Submissions);
    }

    [Theory]
    [InlineData("gpu", WorkerEngineProfileDto.PortableRegionProfile, true)]
    [InlineData("npu", WorkerEngineProfileDto.PortableRegionProfile, true)]
    [InlineData("cpu", WorkerEngineProfileDto.PortableRegionProfile, true)]
    [InlineData("gpu", null, false)]
    [InlineData("npu", "unsupported", false)]
    [InlineData("other", WorkerEngineProfileDto.PortableRegionProfile, false)]
    public async Task BudgetAcceptsPortableAccelerationOnlyWithCompatibleRequestAndReceipt(
        string engine, string? profile, bool accepted)
    {
        using var worker = new Scheduler(RunTarget.Network, "/api/tasks")
        {
            Billing = _ => new(0.25m, "0.25", "0.125", Engine: engine, PortableProfile: profile),
            Quote = q => q with { UnitPriceUsd = "0.5", MaximumUsd = "0.5" }
        };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Network,
            new(1, 4096, 60, Scope), default);
        var history = new List<RegionProgress>();
        await using var session = offer.Accept(Scope, RunTarget.Network, 0.5m, 1, history.Add, default);
        RegionResult Run() => session.Execute(Program, [BitConverter.GetBytes(2f)], session.Policy, default);
        if (accepted)
        {
            var result = Run();
            Assert.Equal(-2f, BitConverter.ToSingle(Assert.Single(result.Tensors)));
            Assert.Equal(engine, result.Delegation?.MeteredProcessor.ToString().ToLowerInvariant());
            Assert.Equal(Processor.Unverified, result.ObservedTarget.Processor);
            Assert.Equal(0.125m, Assert.Single(history).EstimatedCost);
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => Run());
            Assert.Empty(history);
        }
        Assert.Equal(1, worker.Receipts);
        Assert.Equal(accepted ? 1 : 0, worker.Downloads);
    }

    [Theory]
    [InlineData("invalid-id", "0", "0")]
    [InlineData("empty-id", "0", "0")]
    [InlineData("understated", "0.5", "0.999999999999")]
    [InlineData("overstated", "0.5", "1.000000000001")]
    [InlineData("rounding", "0.0000000000001", "0.0000000000002")]
    [InlineData("overflow", "79228162514264337593543950335", "1")]
    public async Task BudgetRejectsInvalidSessionBeforeAnyUpload(string scenario, string unit, string maximum)
    {
        using var worker = new Scheduler(RunTarget.Network, "/api/tasks")
        {
            Quote = q => q with
            {
                UnitPriceUsd = unit, MaximumUsd = maximum,
                QuoteId = scenario switch
                {
                    "invalid-id" => "not-a-session",
                    "empty-id" => Guid.Empty.ToString("N"),
                    _ => q.QuoteId
                }
            }
        };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            api.QuoteAsync(RunTarget.Network, new(2, 4096, 60, Scope), default));
        Assert.Equal(0, worker.Uploads);
        Assert.Empty(worker.Submissions);
    }

    [Theory]
    [InlineData("submission")]
    [InlineData("poll")]
    [InlineData("maximum")]
    [InlineData("charge")]
    [InlineData("own")]
    [InlineData("line")]
    [InlineData("outstanding")]
    [InlineData("transfers")]
    [InlineData("unit")]
    [InlineData("count")]
    [InlineData("missing")]
    [InlineData("estimate")]
    public async Task BudgetConflictsStopBeforeDownloadingOrStartingAnotherCall(string scenario)
    {
        const decimal over = 0.500000000001m;
        var valid = new Settlement(0.25m, "0.25", "0.125");
        var bill = scenario switch
        {
            "submission" => valid with { Estimate = over },
            "poll" => valid with { FinalEstimate = over },
            "maximum" => valid with { Maximum = "0.500000000001" },
            "charge" => valid with { Charged = "0.250000000001" },
            "own" => valid with { Own = true },
            "line" => valid with { LineCharge = "0.125000000001" },
            "outstanding" => valid with { Reserved = "0.000000000001" },
            "transfers" => valid with { Transfers = true },
            "unit" => valid with { Unit = "step" },
            "count" => valid with { Items = 2 },
            "missing" => valid with { Charged = null },
            _ => valid with { Estimate = 0.2m }
        };
        using var worker = new Scheduler(RunTarget.Mixed, "/api/mixed/tasks")
        {
            Selected = Processor.Cpu, Scenario = scenario == "poll" ? "poll" : "direct",
            Quote = q => q with { UnitPriceUsd = "0.5", MaximumUsd = "1" },
            Billing = _ => bill
        };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Mixed, new(2, 4096, 60, Scope), default);
        await using (var session = offer.Accept(Scope, RunTarget.Mixed, 1, 2, _ => Assert.Fail(), default))
        {
            void Run() => session.Execute(Program, [BitConverter.GetBytes(2f)], session.Policy, default);
            Assert.Throws<InvalidDataException>(Run);
            Assert.ThrowsAny<OperationCanceledException>(Run);
        }
        Assert.Equal(1, worker.Closed);
        Assert.Equal(1, worker.Calls);
        Assert.Equal(2, worker.Uploads);
        Assert.Equal(0, worker.Deliveries);
        Assert.Equal(0, worker.Downloads);
        Assert.Equal(scenario is "submission" or "poll" ? 0 : 1, worker.Receipts);
    }

    [Theory]
    [InlineData(RunTarget.Mixed, "/api/mixed/tasks")]
    [InlineData(RunTarget.Network, "/api/tasks")]
    [InlineData(RunTarget.Personal, "/api/personal/tasks")]
    public async Task BudgetCountsSettledAmountsOnlyOnceAfterLostAcknowledgements(RunTarget target, string path)
    {
        bool personal = target == RunTarget.Personal;
        bool ownFirst = target != RunTarget.Network;
        using var worker = new Scheduler(target, path)
        {
            Scenario = "lost-ack",
            Quote = q => personal ? q : q with { UnitPriceUsd = "0.000000000004", MaximumUsd = "0.000000000008" },
            Billing = call => personal ? new() : new(0.000000000003m, "0.000000000003",
                ownFirst && call == 1 ? "0" : "0.000000000002", Own: ownFirst && call == 1)
        };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(target, new(2, 4096, 60, Scope), default);
        var history = new List<RegionProgress>();
        await using (var session = offer.Accept(Scope, target, personal ? 0 : 0.000000000008m, 2, history.Add, default))
        {
            foreach (float input in new[] { 2f, -3f })
            {
                var result = session.Execute(Program, [BitConverter.GetBytes(input)], session.Policy, default);
                Assert.Equal(-input, BitConverter.ToSingle(Assert.Single(result.Tensors)));
            }
        }
        Assert.Equal(2, history.Count);
        Assert.Equal(ownFirst ? 0 : 0.000000000002m, history[0].EstimatedCost);
        Assert.Equal(personal ? 0 : ownFirst ? 0.000000000002m : 0.000000000004m, history[1].EstimatedCost);
        Assert.Equal(4, worker.Submissions.Count);
        Assert.Equal(2, worker.Submissions.Distinct().Count());
        Assert.Equal(2, worker.Calls);
        Assert.Equal(2, worker.Downloads);
        Assert.Equal(2, worker.Receipts);
        Assert.Equal(1, worker.Closed);
        Assert.Equal(2 * history[0].ReservedBytes, history[1].ReservedBytes);
        Assert.True(worker.Transferred < history[1].ReservedBytes);
    }

    [Theory]
    [InlineData("Failed", 0, false, false, true)]
    [InlineData("Failed", 4, false, false, true)]
    [InlineData("Failed", 2, false, false, false)]
    [InlineData("Failed", 5, false, false, false)]
    [InlineData("Failed", 0, true, false, false)]
    [InlineData("Failed", 0, false, true, false)]
    [InlineData("InProgress", 0, false, false, false)]
    public async Task ReleasedHoldCannotAuthorizeAnotherCallOrHideAnIdentityMismatch(
        string status, int tenths, bool wrongJob, bool wrongTarget, bool failed)
    {
        using var worker = new Scheduler(RunTarget.Network, "/api/tasks")
        {
            Scenario = "poll",
            Quote = q => q with { UnitPriceUsd = "0.5", MaximumUsd = "1" },
            Billing = _ => new(0.4m, FinalEstimate: tenths / 10m, FinalStatus: status,
                WrongJob: wrongJob, WrongTarget: wrongTarget)
        };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Network, new(2, 4096, 60, Scope), default);
        await using (var session = offer.Accept(Scope, RunTarget.Network, 1, 2, _ => Assert.Fail(), default))
        {
            void Run() => session.Execute(Program, [BitConverter.GetBytes(2f)], session.Policy, default);
            if (failed) Assert.Throws<InvalidOperationException>(Run);
            else Assert.Throws<InvalidDataException>(Run);
            Assert.ThrowsAny<OperationCanceledException>(Run);
        }
        Assert.Equal(1, worker.Calls);
        Assert.Equal(1, worker.Canceled);
        Assert.Equal(1, worker.Closed);
        Assert.Equal(0, worker.Receipts);
        Assert.Equal(0, worker.Downloads);
    }

    [Fact]
    public async Task BudgetAllowsFinalPolledChargeBelowTheReservation()
    {
        using var worker = new Scheduler(RunTarget.Network, "/api/tasks")
        {
            Selected = Processor.Cpu, Scenario = "poll",
            Quote = q => q with { UnitPriceUsd = "0.5", MaximumUsd = "0.5" },
            Billing = _ => new(0.4m, "0.4", "0.1", FinalEstimate: 0.1m)
        };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Network, new(1, 4096, 60, Scope), default);
        var history = new List<RegionProgress>();
        await using var session = offer.Accept(Scope, RunTarget.Network, 0.5m, 1, history.Add, default);
        session.Execute(Program, [BitConverter.GetBytes(3f)], session.Policy, default);
        Assert.Equal(0.1m, Assert.Single(history).EstimatedCost);
        Assert.Equal(1, worker.Calls);
        Assert.Equal(1, worker.Receipts);
    }
}
