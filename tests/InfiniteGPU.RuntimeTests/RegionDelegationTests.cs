using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class RegionDelegationTests
{
    private static readonly string Scope = new('b', 64);
    private static readonly Region Program = new([new(ScalarType.Float32, [1])],
        [new(new TensorOperation(OperationKind.Neg), [0])], [1], 256);
    private static readonly ExecutionPolicy Automatic = new(null, true);

    [Theory]
    [InlineData(Processor.Cpu)]
    [InlineData(Processor.Gpu)]
    [InlineData(Processor.Npu)]
    public async Task AutomaticUsesLivePlacementWithAnUnchangedScope(Processor assigned)
    {
        using var worker = new Scheduler(RunTarget.Network, "/api/tasks") { Selected = assigned };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var limits = new RegionQuoteRequest(1, 4096, 60, Scope);
        var offer = await api.QuoteAsync(RunTarget.Network, limits, default);
        await using var session = offer.Accept(Scope, RunTarget.Network, 0, 5, _ => { }, default);
        var response = session.Execute(Program, [BitConverter.GetBytes(2f)], session.Policy, default);
        Assert.Equal(-2f, BitConverter.ToSingle(response.Tensors.Single()));
        Assert.Equal(1, worker.Receipts);
        Assert.Equal(1, worker.Downloads);
        var report = Assert.IsType<DelegatedExecution>(response.Delegation);
        Assert.Equal(assigned, report.MeteredProcessor);
        Assert.Equal(Processor.Unverified, response.ObservedTarget.Processor);
        Assert.False(report.Reassigned);
        Assert.False(report.OwnDevice);
        Assert.Equal(1, report.Sequence);
        Assert.Equal(RegionPhase.Inference, report.Phase);
        Assert.Equal(response.Elapsed, report.RoundTrip);
        Assert.Equal(worker.Transferred, report.UploadedBytes + report.DownloadedBytes);
    }

    [Fact]
    public async Task ReuseFingerprintsCoverWholeFilesOnlyForNegotiatedSessions()
    {
        string? previousGraph = null;
        string? previousInput = null;
        foreach (int version in new[] { 0, 1, RegionSourceDigests.Version, RegionSourceDigests.Version })
        {
            using var worker = new Scheduler(RunTarget.Network, "/api/tasks")
            {
                Selected = Processor.Cpu, Quote = offer => offer with { RegionReuseVersion = version }
            };
            using var http = worker.CreateClient();
            var api = new RegionApi(http, () => "test-only", worker);
            if (version != RegionSourceDigests.Version)
            {
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    api.QuoteAsync(RunTarget.Network, new(3, 4096, 60, Scope), default));
                Assert.Equal(0, worker.Uploads);
                continue;
            }
            var offer = await api.QuoteAsync(RunTarget.Network, new(3, 4096, 60, Scope), default);
            var progress = new List<RegionProgress>();
            await using var session = offer.Accept(Scope, RunTarget.Network, 0, 5, progress.Add, default);
            foreach (float x in new[] { 1f, 1f, 2f })
                Assert.Equal(-x, BitConverter.ToSingle(session.Execute(Program, [BitConverter.GetBytes(x)],
                    session.Policy, default).Tensors.Single()));
            Assert.Equal(4, worker.Uploads);
            Assert.Equal(3, worker.Receipts);
            Assert.True(worker.Transferred < progress[^1].ReservedBytes);
            Assert.Equal(3 * progress[0].ReservedBytes, progress[^1].ReservedBytes);
            Assert.Equal(3, worker.Sources.Count);
            var first = worker.Sources[0];
            Assert.All(worker.Sources, files => Assert.Equal(first.Graph, files.Graph));
            Assert.Equal(first.Inputs[0], worker.Sources[1].Inputs[0]);
            Assert.NotEqual(first.Inputs[0], worker.Sources[2].Inputs[0]);
            Assert.NotEqual(previousGraph, first.Graph);
            Assert.NotEqual(previousInput, first.Inputs[0]);
            previousGraph = first.Graph;
            previousInput = first.Inputs[0];
        }
    }

    [Fact]
    public async Task ReuseSkipsOnlyMatchingPhysicalFilesAndDoesNotLowerTheTransferCeiling()
    {
        using var worker = ReuseScheduler();
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Network, new(4, 4096, 60, Scope), default);
        var progress = new List<RegionProgress>();
        await using var session = offer.Accept(Scope, RunTarget.Network, 0, 5, progress.Add, default);
        var reports = new List<DelegatedExecution>();
        foreach (float x in new[] { 1f, 1f, 1f, 2f })
        {
            var result = session.Execute(Program, [BitConverter.GetBytes(x)], session.Policy, default);
            Assert.Equal(-x, BitConverter.ToSingle(result.Tensors.Single()));
            reports.Add(Assert.IsType<DelegatedExecution>(result.Delegation));
        }
        Assert.Equal([1, 2, 3, 4], reports.Select(r => r.Sequence));
        Assert.Equal(0, reports[1].UploadedBytes);
        Assert.Equal(reports[0].UploadedBytes, reports[2].UploadedBytes);
        Assert.InRange(reports[3].UploadedBytes, 1, reports[0].UploadedBytes - 1);
        Assert.Equal(worker.Transferred, reports.Sum(r => r.UploadedBytes + r.DownloadedBytes));
        Assert.Equal(5, worker.Uploads);
        Assert.Equal(4, worker.Receipts);
        Assert.Equal(2, worker.Aliases.Count);
        Assert.True(worker.Aliases[0].Graph);
        Assert.Equal([0], worker.Aliases[0].Inputs);
        Assert.True(worker.Aliases[1].Graph);
        Assert.Empty(worker.Aliases[1].Inputs);
        Assert.True(worker.Transferred < progress[^1].ReservedBytes);
        Assert.Equal(progress[0].ReservedBytes * 4, progress[^1].ReservedBytes);
    }

    [Theory]
    [InlineData("reuse")]
    [InlineData("lost-ack")]
    [InlineData("unavailable")]
    public async Task VerifiedOutputAvoidsOnePhysicalUploadAndNeverCreatesAnAliasChain(string scenario)
    {
        using var worker = ReuseScheduler(scenario);
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Network, new(3, 4096, 60, Scope), default);
        var progress = new List<RegionProgress>();
        await using var session = offer.Accept(Scope, RunTarget.Network, 0, 5, progress.Add, default);
        var reports = new List<DelegatedExecution>();
        byte[] next = BitConverter.GetBytes(2f);
        foreach (float expected in new[] { -2f, 2f, -2f })
        {
            var result = session.Execute(Program, [next], session.Policy, default);
            next = result.Tensors.Single();
            Assert.Equal(expected, BitConverter.ToSingle(next));
            reports.Add(Assert.IsType<DelegatedExecution>(result.Delegation));
        }
        Assert.Equal(3, worker.Calls);
        Assert.Equal(3, worker.Receipts);
        Assert.Equal(progress[0].ReservedBytes * 3, progress[^1].ReservedBytes);
        Assert.Equal(worker.Transferred, reports.Sum(r => r.UploadedBytes + r.DownloadedBytes));
        Assert.Equal(new RegionOutputReference(0, "t1"), Assert.Single(worker.Aliases[0].Outputs!));
        Assert.Empty(worker.Aliases[0].Inputs);
        Assert.Equal(reports[0].UploadedBytes, reports[2].UploadedBytes);
        if (scenario == "unavailable")
        {
            Assert.Equal(6, worker.Uploads);
            Assert.Equal(reports[0].UploadedBytes, reports[1].UploadedBytes);
        }
        else
        {
            Assert.Single(worker.Aliases);
            Assert.Equal(4, worker.Uploads);
            Assert.Equal(0, reports[1].UploadedBytes);
        }
    }

    [Theory]
    [InlineData("unavailable", true)]
    [InlineData("unexpected", false)]
    [InlineData("unauthorized", false)]
    public async Task OnlyAnExplicitUnreservedSourceRefusalAllowsOneFallback(string scenario, bool allowed)
    {
        using var worker = ReuseScheduler(scenario);
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Network, new(2, 4096, 60, Scope), default);
        var progress = new List<RegionProgress>();
        await using var session = offer.Accept(Scope, RunTarget.Network, 0, 5, progress.Add, default);
        session.Execute(Program, [BitConverter.GetBytes(1f)], session.Policy, default);
        RegionResult Next() => session.Execute(Program, [BitConverter.GetBytes(2f)], session.Policy, default);
        if (allowed)
        {
            Assert.Equal(-2f, BitConverter.ToSingle(Next().Tensors.Single()));
            Assert.Equal(4, worker.Uploads);
            Assert.Equal(2, worker.Receipts);
            Assert.Equal(3, worker.Submissions.Count);
            using var refused = JsonDocument.Parse(worker.Submissions[1]);
            using var accepted = JsonDocument.Parse(worker.Submissions[2]);
            Assert.Equal(refused.RootElement.GetProperty("task").GetRawText(),
                accepted.RootElement.GetProperty("task").GetRawText());
            Assert.False(accepted.RootElement.GetProperty("workload").TryGetProperty("reuse", out _));
            Assert.Equal(progress[0].ReservedBytes * 2, progress[^1].ReservedBytes);
            Assert.Equal(worker.Transferred, progress[^1].ReservedBytes);
            Assert.Equal(0, worker.Canceled);
        }
        else
        {
            Assert.Throws<HttpRequestException>(() => Next());
            Assert.Equal(3, worker.Uploads);
            Assert.Equal(1, worker.Receipts);
            Assert.Equal(2, worker.Submissions.Count);
        }
    }

    [Fact]
    public async Task CancellationWhileResolvingSourcesCannotStartFallbackOrReserveAnotherCall()
    {
        using var stop = new CancellationTokenSource();
        using var worker = ReuseScheduler("unavailable", stop.Cancel);
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Network, new(2, 4096, 60, Scope), default);
        var session = offer.Accept(Scope, RunTarget.Network, 0, 5, _ => { }, default);
        await using (session)
        {
            session.Execute(Program, [BitConverter.GetBytes(1f)], session.Policy, default);
            Assert.ThrowsAny<OperationCanceledException>(() =>
                session.Execute(Program, [BitConverter.GetBytes(1f)], session.Policy, stop.Token));
        }
        Assert.Equal(2, worker.Uploads);
        Assert.Equal(1, worker.Receipts);
        Assert.Equal(2, worker.Submissions.Count);
        Assert.Equal(1, worker.Closed);
    }

    private static Scheduler ReuseScheduler(string? scenario = null, Action? resolving = null) => new(RunTarget.Network, "/api/tasks")
    {
        Scenario = scenario, Selected = Processor.Cpu, ResolvingSource = resolving,
        Quote = offer => offer with { RegionReuseVersion = RegionSourceDigests.Version, ReuseSources = true }
    };

    [Fact]
    public async Task OldQuoteCannotSilentlyOverrideAutomaticPlacement()
    {
        using var worker = new Scheduler(RunTarget.Network, "/api/tasks") { Selected = Processor.Cpu, Scenario = "legacy" };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            api.QuoteAsync(RunTarget.Network, new(1, 4096, 60, Scope), default));
        Assert.Equal(0, worker.Uploads);
    }

    [Theory]
    [InlineData("direct", 0)]
    [InlineData("direct-corrupt", 1)]
    [InlineData("direct-partial", 1)]
    [InlineData("direct-offline", 1)]
    public async Task DirectResultsRequireTheCanonicalReceiptAndFallBackToStorage(string scenario, int downloads)
    {
        using var worker = new Scheduler(RunTarget.Network, "/api/tasks") { Selected = Processor.Cpu, Scenario = scenario };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Network, new(1, 4096, 60, Scope), default);
        await using var session = offer.Accept(Scope, RunTarget.Network, 0, 5, _ => { }, default);
        var response = session.Execute(Program, [BitConverter.GetBytes(2f)], session.Policy, default);
        Assert.Equal(-2f, BitConverter.ToSingle(response.Tensors.Single()));
        Assert.Equal(1, worker.Receipts);
        Assert.Equal(1, worker.Deliveries);
        Assert.Equal(1, worker.DisposedDeliveries);
        Assert.Equal(downloads, worker.Downloads);
        var report = Assert.IsType<DelegatedExecution>(response.Delegation);
        Assert.True(report.DownloadedBytes > 0);
        Assert.Equal(downloads == 0 ? report.DownloadedBytes : 0, report.DirectBytes);
        Assert.Equal(1, worker.Calls);
    }

    [Fact]
    public void EstimatesResolvedShapeWorkForAutomaticPlacement()
    {
        var multiply = new Region([new(ScalarType.Float32, [4, 2, 8]), new(ScalarType.Float32, [8, 3])],
            [new(new TensorOperation(OperationKind.MatMul), [0, 1])], [2], 1024);
        Assert.Equal(4 * 2 * 3 * 8 * 2, RegionWork.Estimate(multiply));
        var conv = new Region([new(ScalarType.Float32, [1, 4, 3, 3]), new(ScalarType.Float32, [6, 2, 2, 2])],
            [new(new Convolution(2, 2, false, [], [], []), [0, 1]), new(new TensorOperation(OperationKind.Relu), [2])],
            [3], 1024);
        Assert.Equal(6 * 2 * 2 * (2 * 2 * 2 * 2 + 1), RegionWork.Estimate(conv));
    }

    [Theory]
    [InlineData(RunTarget.Network, "/api/tasks")]
    [InlineData(RunTarget.Mixed, "/api/mixed/tasks")]
    [InlineData(RunTarget.Personal, "/api/personal/tasks")]
    public async Task ConsentPinsTargetAndResultsAreReadFromWorker(RunTarget target, string path)
    {
        using var worker = new Scheduler(target, path);
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(target, new(2, 4096, 60, Scope), default);
        Assert.Throws<InvalidOperationException>(() => offer.Accept("other", target, 0, 10, _ => { }, default));
        Assert.Throws<InvalidOperationException>(() => offer.Accept(Scope, target, 1, 10, _ => { }, default));
        Assert.Equal(0, worker.Uploads);
        var progress = new List<RegionProgress>();
        await using (var session = offer.Accept(Scope, target, 0, 10, progress.Add, default))
        {
            Assert.Throws<InvalidOperationException>(() => offer.Accept(Scope, target, 0, 10, progress.Add, default));
            foreach (float input in new[] { -3f, 4f })
            {
                var response = session.Execute(Program, [BitConverter.GetBytes(input)], Automatic, default);
                Assert.Equal(-input, BitConverter.ToSingle(Assert.Single(response.Tensors)));
                Assert.Equal(Processor.Unverified, response.Target.Processor);
                Assert.Equal(target == RunTarget.Personal, response.Delegation?.OwnDevice);
            }
            Assert.Throws<RegionLimitException>(() => session.Execute(Program, [BitConverter.GetBytes(0f)], Automatic, default));
        }
        Assert.Equal(3, worker.Uploads);
        Assert.Equal(2, worker.Calls);
        Assert.Equal(1, worker.Closed);
        Assert.Equal(2, progress[^1].Operations);
        Assert.Equal(2 * progress[0].ReservedBytes, progress[^1].ReservedBytes);
    }

    [Theory]
    [InlineData(Processor.Npu)]
    [InlineData(Processor.Gpu)]
    public async Task CallerCannotForceAnAcceleratorBetweenCalls(Processor processor)
    {
        using var worker = new Scheduler(RunTarget.Mixed, "/api/mixed/tasks") { Selected = processor };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var limits = new RegionQuoteRequest(3, 4096, 60, Scope);
        var offer = await api.QuoteAsync(RunTarget.Mixed, limits, default);
        await using var session = offer.Accept(Scope, RunTarget.Mixed, 0, 5, _ => { }, default);
        Assert.Equal(Automatic, session.Policy);
        // The fake worker verifies the wire contract only. Its local reference computation is CPU.
        var response = session.Execute(Program, [BitConverter.GetBytes(1f)], session.Policy, default);
        Assert.Equal(Processor.Unverified, response.Target.Processor);
        Assert.Throws<NotSupportedException>(() => session.Execute(Program, [BitConverter.GetBytes(1f)], new(processor, true), default));
        Assert.Equal(2, worker.Uploads);
        Assert.Equal(1, worker.Calls);
    }

    [Theory]
    [InlineData("direct-retry", true)]
    [InlineData("retry", true)]
    [InlineData("retry-other-task", false)]
    [InlineData("retry-other-origin", false)]
    [InlineData("retry-other-winner", false)]
    [InlineData("retry-late-result", false)]
    [InlineData("retry-double-charge", false)]
    [InlineData("retry-unexpected-charge", false)]
    [InlineData("retry-unfinished", false)]
    [InlineData("retry-unrelated", false)]
    [InlineData("retry-duplicate", false)]
    [InlineData("retry-skipped", false)]
    [InlineData("retry-extra", false)]
    [InlineData("retry-cycle", false)]
    [InlineData("retry-phase", false)]
    [InlineData("retry-extra-phase", false)]
    [InlineData("retry-synthetic", false)]
    public async Task ReplacementRequiresCompleteAuthenticatedHistoryAndFinalResult(string scenario, bool accepted)
    {
        using var worker = new Scheduler(RunTarget.Network, "/api/tasks") { Scenario = scenario, Selected = Processor.Cpu };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Network, new(1, 4096, 60, Scope), default);
        await using var session = offer.Accept(Scope, RunTarget.Network, 0, 5, _ => { }, default);
        RegionResult Execute() => session.Execute(Program, [BitConverter.GetBytes(5f)], session.Policy, default);
        if (accepted)
        {
            var result = Execute();
            Assert.Equal(-5f, BitConverter.ToSingle(Assert.Single(result.Tensors)));
            Assert.True(result.Delegation?.Reassigned);
            Assert.Equal(0, result.Delegation?.DirectBytes);
        }
        else
            Assert.Throws<InvalidDataException>(Execute);
        Assert.Single(worker.Submissions);
        Assert.Equal(1, worker.Calls);
        Assert.Equal(1, worker.Receipts);
        Assert.Equal(1, worker.Histories);
        Assert.Equal(accepted ? 1 : 0, worker.Downloads);
        Assert.Equal(0, worker.Deliveries);
    }

    [Theory]
    [InlineData("cpu")]
    [InlineData("wrong-work")]
    [InlineData("other-task")]
    [InlineData("training")]
    [InlineData("other-profile")]
    [InlineData("synthetic")]
    [InlineData("other-owner")]
    [InlineData("multiple-lines")]
    public async Task MismatchedAcceleratorReceiptPreventsResultDownload(string scenario)
    {
        using var worker = new Scheduler(RunTarget.Network, "/api/tasks") { Selected = Processor.Npu, Scenario = scenario };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Network, new(1, 4096, 60, Scope), default);
        await using var session = offer.Accept(Scope, RunTarget.Network, 0, 5, _ => Assert.Fail(), default);
        Assert.Throws<InvalidDataException>(() => session.Execute(Program, [BitConverter.GetBytes(1f)], session.Policy, default));
        Assert.Equal(1, worker.Calls);
        Assert.Equal(0, worker.Downloads);
    }

    [Theory]
    [InlineData("quota")]
    [InlineData("malformed")]
    [InlineData("tampered")]
    [InlineData("wrong-storage")]
    [InlineData("wrong-scope")]
    [InlineData("wrong-job")]
    public async Task RejectUntrustedDataAndRespectCeilings(string scenario)
    {
        using var worker = new Scheduler(RunTarget.Personal, "/api/personal/tasks") { Scenario = scenario };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var quote = api.QuoteAsync(RunTarget.Personal, new(1, scenario == "quota" ? 1 : 4096, 60, Scope), default);
        if (scenario == "wrong-scope")
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => quote);
            Assert.Equal(0, worker.Uploads);
            return;
        }
        await using var session = (await quote).Accept(Scope, RunTarget.Personal, 0, 5, _ => Assert.Fail(), default);
        void Execute() => session.Execute(Program, [scenario == "malformed" ? [0] : BitConverter.GetBytes(1f)], Automatic, default);
        if (scenario == "quota") Assert.Throws<RegionLimitException>(Execute);
        else Assert.Throws<InvalidDataException>(Execute);
        Assert.ThrowsAny<OperationCanceledException>(Execute);
        if (scenario is "malformed" or "quota" or "wrong-storage") Assert.Equal(0, worker.Uploads);
        if (scenario == "wrong-job") Assert.Equal(1, worker.Canceled);
    }

    [Theory]
    [InlineData("lost-ack", 2)]
    [InlineData("temporary", 3)]
    [InlineData("forbidden", 1)]
    [InlineData("offline", 3)]
    public async Task OnlyTheSameSubmissionCanRecoverAfterAnInterruptedReply(string scenario, int attempts)
    {
        using var worker = new Scheduler(RunTarget.Mixed, "/api/mixed/tasks")
            { Scenario = scenario, Selected = Processor.Cpu };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Mixed, new(1, 4096, 60, Scope), default);
        await using var session = offer.Accept(Scope, RunTarget.Mixed, 0, 5, _ => { }, default);
        RegionResult Run() => session.Execute(Program, [BitConverter.GetBytes(8f)], session.Policy, default);
        if (scenario is "forbidden" or "offline")
        {
            Assert.Throws<HttpRequestException>(() => Run());
            Assert.Equal(0, worker.Calls);
            Assert.Equal(1, worker.Canceled);
        }
        else
        {
            Assert.Equal(-8f, BitConverter.ToSingle(Assert.Single(Run().Tensors)));
            Assert.Equal(1, worker.Calls);
            Assert.Equal(1, worker.Downloads);
            Assert.Equal(1, worker.Receipts);
        }
        Assert.Equal(2, worker.Uploads);
        Assert.Equal(attempts, worker.Submissions.Count);
        Assert.Single(worker.Submissions.Distinct());
    }

    [Theory]
    [InlineData("lost-result", 2)]
    [InlineData("result-unavailable", 3)]
    [InlineData("result-forbidden", 1)]
    [InlineData("result-interrupted", 1)]
    [InlineData("wrong-result-subtask", 0)]
    [InlineData("direct-wrong-result-subtask", 0)]
    [InlineData("direct-malformed-digest", 0)]
    public async Task ReconnectOnlyToTheExactCompletedOutputWithoutReexecuting(string scenario, int attempts)
    {
        using var worker = new Scheduler(RunTarget.Mixed, "/api/mixed/tasks")
            { Scenario = scenario, Selected = Processor.Cpu };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Mixed, new(1, 4096, 60, Scope), default);
        await using var session = offer.Accept(Scope, RunTarget.Mixed, 0, 5, _ => { }, default);
        RegionResult Run() => session.Execute(Program, [BitConverter.GetBytes(2f)], session.Policy, default);
        if (attempts == 0) Assert.Throws<InvalidDataException>(() => Run());
        else if (scenario == "result-forbidden") Assert.Throws<HttpRequestException>(() => Run());
        else if (scenario == "result-interrupted") Assert.Throws<HttpIOException>(() => Run());
        else Assert.Equal(-2f, BitConverter.ToSingle(Run().Tensors.Single()));
        Assert.Equal(attempts, worker.Downloads);
        if (attempts == 0) Assert.Empty(worker.References);
        else Assert.Single(worker.References.Distinct());
        Assert.Single(worker.Submissions);
        Assert.Equal(1, worker.Calls);
        Assert.Equal(2, worker.Uploads);
        Assert.Equal(1, worker.Receipts);
        Assert.Equal(0, worker.Canceled);
        Assert.Equal(0, worker.Deliveries);
        Assert.Equal(scenario.StartsWith("direct", StringComparison.Ordinal) ? 1 : 0, worker.DisposedDeliveries);
    }

    [Theory]
    [InlineData("close-ack", 2)]
    [InlineData("close-offline", 3)]
    [InlineData("close-forbidden", 1)]
    [InlineData("never-submitted", 1)]
    public async Task CloseIsIdempotentAndDoesNotMaskAuthorizationFailures(string scenario, int attempts)
    {
        using var worker = new Scheduler(RunTarget.Personal, "/api/personal/tasks") { Scenario = scenario };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Personal, new(1, 4096, 60, Scope), default);
        var session = offer.Accept(Scope, RunTarget.Personal, 0, 5, _ => { }, default);
        if (scenario != "never-submitted")
            session.Execute(Program, [BitConverter.GetBytes(1f)], session.Policy, default);
        var close = session.DisposeAsync().AsTask();
        if (scenario is "close-forbidden" or "close-offline") await Assert.ThrowsAsync<HttpRequestException>(() => close);
        else await close;
        Assert.Equal(attempts, worker.Closed);
        Assert.Single(worker.Closures.Distinct());
        Assert.Equal(scenario == "never-submitted" ? 0 : 1, worker.Calls);
    }

    [Theory]
    [InlineData("session")]
    [InlineData("call")]
    [InlineData("dispose")]
    public async Task InterpreterStopClosesReservationWhileAnUncooperativeDownloadIsStillPending(string source)
    {
        using var stop = new CancellationTokenSource();
        using var worker = new Scheduler(RunTarget.Network, "/api/tasks") { Scenario = "late-result" };
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var offer = await api.QuoteAsync(RunTarget.Network, new(2, 4096, 60, Scope), default);
        await using var session = offer.Accept(Scope, RunTarget.Network, 0, 5, _ => Assert.Fail(),
            source == "session" ? stop.Token : default);
        var running = Task.Factory.StartNew(() => session.Execute(Program, [BitConverter.GetBytes(1f)],
            session.Policy, source == "call" ? stop.Token : default), default, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            var download = await worker.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            void SubmitAgain() => session.Execute(Program, [BitConverter.GetBytes(2f)], session.Policy, default);
            Assert.Throws<InvalidOperationException>(SubmitAgain);
            if (source != "dispose")
            {
                await stop.CancelAsync();
                await worker.CloseStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.ThrowsAny<OperationCanceledException>(SubmitAgain);
            }
            var first = session.DisposeAsync().AsTask();
            var second = session.DisposeAsync().AsTask();
            Assert.Throws<ObjectDisposedException>(SubmitAgain);
            Assert.True(download.IsCancellationRequested);
            await worker.CloseStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            worker.Resume.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
            Assert.Equal(1, worker.Closed);
            Assert.Equal(1, worker.Calls);
        }
        finally { worker.Resume.TrySetResult(); }
    }

    private sealed class Scheduler(RunTarget target, string path) : HttpMessageHandler, IRegionArtifacts, IRegionDelivery
    {
        internal string? Scenario { get; init; }
        internal int Negations { get; init; } = 1;
        internal (long Operations, long TensorBytes)[]? ExpectedWork { get; init; }
        internal Processor Selected { get; init; } = Processor.Cpu;
        internal Func<RegionQuoteDto, RegionQuoteDto> Quote { get; init; } = quote => quote;
        internal Func<int, Settlement> Billing { get; init; } = _ => new();
        internal int Uploads, Downloads, Calls, Closed, Canceled, Receipts;
        internal int Deliveries, DisposedDeliveries;
        private readonly Guid _quote = Guid.NewGuid();
        private bool _training;
        internal List<string> Phases { get; } = [];
        private readonly Guid _replacement = Guid.NewGuid();
        private bool Retried => Scenario?.Contains("retry", StringComparison.Ordinal) == true;
        internal int Histories;
        internal long Transferred;
        internal List<string> Submissions { get; } = [];
        internal List<RegionSourceDigests> Sources { get; } = [];
        internal List<RegionSourceReuse> Aliases { get; } = [];
        internal Action? ResolvingSource { get; init; }
        private Guid _previousTask;
        private Guid? _deliveryTask;
        internal List<string> Closures { get; } = [];
        internal List<string> References { get; } = [];
        internal TaskCompletionSource<CancellationToken> DownloadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CloseStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string _outputName = string.Empty;
        private byte[] _model = [], _input = [], _result = [];
        private Guid _task, _subtask;

        public HttpClient CreateClient() => new(this, false) { BaseAddress = new Uri("https://api.invalid/") };
        public bool IsStorage(Uri address) => address.Host == "storage.invalid";

        public ValueTask<IRegionDelivery?> BeginDeliveryAsync(Guid quote, Guid task, int[] lengths,
            Func<int, ReadOnlyMemory<byte>, int>? measuredLength, CancellationToken ct)
        {
            Assert.Equal(_quote, quote);
            // A fully reused region asks for no upload ticket. Its new task id
            // becomes authoritative when it is submitted, after this callback.
            Assert.NotEqual(Guid.Empty, task);
            Assert.NotEqual(_previousTask, task);
            _deliveryTask = task;
            Assert.Equal(_input.Length, Assert.Single(lengths));
            Assert.Null(measuredLength);
            if (Scenario?.StartsWith("direct", StringComparison.Ordinal) != true)
                return ValueTask.FromResult<IRegionDelivery?>(null);
            return ValueTask.FromResult<IRegionDelivery?>(this);
        }

        byte[]? IRegionDelivery.Take(int index)
        {
            Assert.Equal(1, Receipts);
            Assert.Equal(0, index);
            Deliveries++;
            if (Scenario == "direct-offline") return null;
            if (Scenario == "direct-partial") return _result[..^1];
            var copy = _result.ToArray();
            if (Scenario == "direct-corrupt") copy[^1] ^= 0x80;
            return copy;
        }

        ValueTask IAsyncDisposable.DisposeAsync()
        {
            DisposedDeliveries++;
            return ValueTask.CompletedTask;
        }

        public async Task<byte[]> DownloadAsync(string reference, int limit, CancellationToken cancellation)
        {
            Downloads++;
            References.Add(reference);
            Assert.Equal(_result.Length, limit);
            if (Scenario == "lost-result" && Downloads == 1)
                throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection lost before headers.");
            if (Scenario == "result-unavailable" && Downloads < 3)
                throw new HttpRequestException("Temporary failure.", null, HttpStatusCode.ServiceUnavailable);
            if (Scenario == "result-forbidden")
                throw new HttpRequestException("Access lost.", null, HttpStatusCode.Forbidden);
            if (Scenario == "result-interrupted")
                throw new HttpIOException(HttpRequestError.ResponseEnded, "Partial artifact.");
            if (Scenario == "late-result")
            {
                DownloadStarted.TrySetResult(cancellation);
                await Resume.Task;
            }
            Transferred += limit;
            if (Scenario == "tampered") _result[^1] ^= 0x80;
            return _result;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            HttpResponseMessage Reply(object data, HttpStatusCode status = HttpStatusCode.OK) =>
                new(status) { RequestMessage = request, Content = JsonContent.Create(data) };
            var route = request.RequestUri!.AbsolutePath;
            if (IsStorage(request.RequestUri))
            {
                Assert.Null(request.Headers.Authorization);
                Assert.Equal(HttpMethod.Put, request.Method);
                var data = await request.Content!.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (route == "/model") _model = data;
                else _input = data;
                Uploads++;
                Transferred += data.Length;
                return Reply(new { }, HttpStatusCode.Created);
            }
            Assert.Equal("api.invalid", request.RequestUri.Host);
            Assert.Equal("test-only", request.Headers.Authorization?.Parameter);
            var body = request.Content == null ? default : await request.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
            var future = DateTimeOffset.UtcNow.AddMinutes(2);
            if (route == path + "/region-quote")
            {
                Assert.False(body.TryGetProperty("requiresGpu", out _));
                Assert.False(body.TryGetProperty("requiresNpu", out _));
                Assert.False(body.TryGetProperty("automatic", out _));
                _training = body.TryGetProperty("trainingPhases", out var training) && training.GetBoolean();
                var requested = body.Deserialize<RegionQuoteRequest>(JsonSerializerOptions.Web)!;
                return Reply(Quote(new RegionQuoteDto(_quote.ToString("N"), future, target, "0", "0",
                    Scenario == "wrong-scope" ? "" : Scope, requested.MaxCalls ?? 4096,
                    requested.MaxOperations ?? 1_048_576)
                    { TrainingPhases = _training, RegionReuseVersion = RegionSourceDigests.Version, ReuseSources = Scenario != "legacy" }));
            }
            if (route == path + "/region-close")
            {
                Closed++;
                Closures.Add(body.GetRawText());
                CloseStarted.TrySetResult();
                if (Scenario == "close-ack" && Closed == 1)
                    throw new HttpRequestException(HttpRequestError.ResponseEnded, "Closing acknowledgement lost.");
                if (Scenario == "close-offline") return Reply(new { }, HttpStatusCode.ServiceUnavailable);
                if (Scenario == "close-forbidden") return Reply(new { }, HttpStatusCode.Forbidden);
                return Reply(new { });
            }
            if (route.EndsWith("/cancel", StringComparison.Ordinal)) { Canceled++; return Reply(new { }); }
            if (route == path + "/upload-url")
            {
                _task = body.GetProperty("taskId").GetGuid();
                _subtask = body.GetProperty("subtaskId").GetGuid();
                var name = body.GetProperty("inputName").GetString()!;
                var type = Enum.Parse<TaskUploadFileType>(body.GetProperty("fileType").GetString()!);
                var blobUri = ArtifactReference.Create(_task, _subtask, type, name, body.GetProperty("fileExtension").GetString()!);
                var uploadUri = (Scenario == "wrong-storage" ? "https://other.invalid/" : "https://storage.invalid/") + name;
                return Reply(new { blobUri, uploadUri, expiresAtUtc = future });
            }
            if (route == path + "/region")
            {
                if (_deliveryTask.HasValue)
                    Assert.Equal(_deliveryTask.Value, body.GetProperty("task").GetProperty("taskId").GetGuid());
                Submissions.Add(body.GetRawText());
                if (Scenario == "forbidden") return Reply(new { }, HttpStatusCode.Forbidden);
                if (Scenario == "offline" || Scenario == "temporary" && Submissions.Count <= 2)
                    return Reply(new { }, HttpStatusCode.ServiceUnavailable);
                bool loseResponse = Scenario == "lost-ack";
                if (loseResponse && Calls == body.GetProperty("sequence").GetInt32())
                    return Reply(new { id = _task, status = "Completed", personal = target == RunTarget.Personal,
                        mixed = target == RunTarget.Mixed, estimatedCost = Billing(Calls).Estimate }, HttpStatusCode.Created);
                Assert.False(body.GetProperty("task").TryGetProperty("resources", out _));
                {
                    var hint = body.GetProperty("workload");
                    if (hint.TryGetProperty("reuse", out var reused))
                    {
                        var alias = reused.Deserialize<RegionSourceReuse>(JsonSerializerOptions.Web)!;
                        Assert.True(alias.Valid(1));
                        Assert.Equal(_previousTask, alias.PreviousTaskId);
                        Aliases.Add(alias);
                        ResolvingSource?.Invoke();
                        if (Scenario is "unavailable" or "unexpected" or "unauthorized")
                            return Reply(new { error = Scenario == "unexpected" ? "other" : RegionSourceReuse.Unavailable },
                                Scenario == "unauthorized" ? HttpStatusCode.Forbidden : HttpStatusCode.PreconditionFailed);
                        if (alias.Outputs != null)
                        {
                            Assert.Equal(new RegionOutputReference(0, _outputName), Assert.Single(alias.Outputs));
                            _input = _result.ToArray();
                        }
                        _task = body.GetProperty("task").GetProperty("taskId").GetGuid();
                        _subtask = body.GetProperty("task").GetProperty("initialSubtaskId").GetGuid();
                    }
                    string phase = hint.GetProperty("phase").GetString()!;
                    Phases.Add(phase);
                    if (_training)
                    {
                        Assert.True(phase is "forward" or "backward");
                        Assert.Equal(WorkerEngineProfileDto.PortableRegionProfile,
                            hint.GetProperty("portableProfile").GetString());
                    }
                    else Assert.Equal("inference", phase);
                    Assert.True(hint.TryGetProperty("sources", out var sources));
                    {
                        var files = sources.Deserialize<RegionSourceDigests>(JsonSerializerOptions.Web)!;
                        var scope = RegionSourceDigests.ScopeFor(_quote, phase);
                        Assert.True(files.Valid(1));
                        Assert.Equal(RegionSourceDigests.Compute(scope, _model), files.Graph);
                        Assert.Equal(RegionSourceDigests.Compute(scope, _input), files.Inputs[0]);
                        Sources.Add(files);
                    }
                    Assert.Matches("^[0-9a-f]{64}$", hint.GetProperty("inputSha256").GetString()!);
                    Assert.Equal(ExpectedWork?[Calls].Operations ?? Negations, hint.GetProperty("operations").GetInt64());
                    Assert.Equal(ExpectedWork?[Calls].TensorBytes ?? (Negations + 1L) * sizeof(float),
                        hint.GetProperty("tensorBytes").GetInt64());
                    Assert.Equal(Negations, hint.GetProperty("steps").GetInt32());
                    Assert.True(hint.GetProperty("float32Only").GetBoolean());
                }
                Assert.Equal(++Calls, body.GetProperty("sequence").GetInt32());
                Assert.Equal(_task, body.GetProperty("task").GetProperty("taskId").GetGuid());
                _previousTask = _task;
                var header = NumpyHeader.Create("<f4", [1]);
                Assert.True(_input.AsSpan().StartsWith(header));
                var x = new DenseTensor<float>(new[] { BitConverter.ToSingle(_input, header.Length) }, [1]);
                using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
                var envelope = Onnx.ModelProto.Parser.ParseFrom(_model);
                var executable = global::InfiniteGPU.Formats.Onnx.RegionModel.HasProgram(envelope)
                    ? global::InfiniteGPU.Formats.Onnx.RegionModel.Compile(PortableRegionGraph.Read(_model), default)
                    : _model;
                using var session = new InferenceSession(executable, options);
                using var result = session.Run([NamedOnnxValue.CreateFromTensor("t0", x)]);
                var output = Assert.Single(result);
                _outputName = output.Name;
                _result = [.. header, .. BitConverter.GetBytes(output.AsTensor<float>().Single())];
                Assert.Equal(_result.Length, body.GetProperty("maxOutputBytes").GetInt32());
                if (loseResponse)
                    throw new HttpRequestException(HttpRequestError.ResponseEnded, "Lost acknowledgement.");
                return Reply(new { id = Scenario == "wrong-job" ? Guid.NewGuid() : _task,
                    status = Scenario == "poll" ? "Pending" : "Completed",
                    personal = target == RunTarget.Personal, mixed = target == RunTarget.Mixed,
                    estimatedCost = Billing(Calls).Estimate }, HttpStatusCode.Created);
            }
            if (route == $"/api/tasks/{_task:D}" && Scenario == "poll")
            {
                var bill = Billing(Calls);
                return Reply(new { id = bill.WrongJob ? Guid.NewGuid() : _task, status = bill.FinalStatus,
                    personal = target == RunTarget.Personal, mixed = (target == RunTarget.Mixed) != bill.WrongTarget,
                    estimatedCost = bill.FinalEstimate });
            }
            if (route == $"/api/tasks/{_task:D}/receipt")
            {
                Receipts++;
                var processor = Selected;
                var bill = Billing(Calls);
                var line = new
                {
                    subtaskId = Scenario == "wrong-work" ? Guid.NewGuid() : Retried ? _replacement : _subtask,
                    engine = bill.Engine ?? (Scenario == "cpu" ? "cpu" : processor.ToString().ToLowerInvariant()),
                    phase = Scenario == "training" ? "training" : "inference",
                    regionPhase = Scenario == "wrong-phase" ? "backward" :
                        _training && Scenario != "missing-phase" ? Phases[^1] : null,
                    chargedUsd = bill.LineCharge ?? bill.Charged,
                    portableProfile = bill.PortableProfile,
                    ownDevice = bill.Own || Scenario == "other-owner" || target == RunTarget.Personal
                };
                return Reply(new
                {
                    taskId = Scenario == "other-task" ? Guid.NewGuid() : _task, status = "Completed",
                    synthetic = Scenario == "synthetic",
                    profile = Scenario == "other-profile" || processor == Processor.Cpu ? "cpu" :
                        processor == Processor.Npu ? "unified" : "gpu",
                    unit = bill.Unit, itemCount = bill.Items, transfersBilled = bill.Transfers,
                    maximumUsd = bill.Maximum, chargedUsd = bill.Charged, reservedUsd = bill.Reserved,
                    lines = Scenario == "multiple-lines" ? new[] { line, line } : new[] { line }
                });
            }
            if (route == $"/api/tasks/{_task:D}/topology")
            {
                Histories++;
                var middle = Guid.NewGuid();
                object Node(Guid id, int attempt, Guid? next, string status, string charge = "0") =>
                    new { subtaskId = id, attempt, replacedBy = next, status, chargedUsd = charge,
                        regionPhase = _training ? Phases[^1] : Scenario == "retry-extra-phase" ? "forward" : null,
                        phase = Scenario == "retry-phase" ? "training" : "inference", itemIndex = 0, itemCount = 1 };
                var nodes = new List<object>
                {
                    Node(Scenario == "retry-other-origin" ? Guid.NewGuid() : _subtask, 1, middle, "Failed",
                        Scenario == "retry-double-charge" ? "0.01" : "0"),
                    Node(Scenario == "retry-duplicate" ? _subtask : middle, Scenario == "retry-skipped" ? 4 : 2,
                        Scenario == "retry-unrelated" ? Guid.NewGuid() : Scenario == "retry-cycle" ? _subtask : _replacement,
                        Scenario == "retry-unfinished" ? "Executing" : "Failed"),
                    Node(Scenario == "retry-other-winner" ? Guid.NewGuid() : _replacement, 3, null, "Completed",
                        Scenario == "retry-unexpected-charge" ? "0.05" : "0")
                };
                if (Scenario == "retry-extra") nodes.Add(Node(Guid.NewGuid(), 4, null, "Completed"));
                return Reply(new { taskId = Scenario == "retry-other-task" ? Guid.NewGuid() : _task,
                    status = "Completed", synthetic = Scenario == "retry-synthetic", nodes });
            }
            Assert.Equal($"/api/tasks/{_task:D}/results", route);
            var resultSubtask = Scenario is "wrong-result-subtask" or "direct-wrong-result-subtask" ? Guid.NewGuid() :
                Retried && Scenario != "retry-late-result" ? _replacement : _subtask;
            var fileUrl = ArtifactReference.Create(_task, resultSubtask, TaskUploadFileType.Output, _outputName, "npy");
            string sha256 = Scenario == "direct-malformed-digest" ? new string('x', 64) : Convert.ToHexString(SHA256.HashData(_result));
            return Reply(new[] { new { name = _outputName, format = "npy", fileUrl, sha256 } });
        }
    }
}
