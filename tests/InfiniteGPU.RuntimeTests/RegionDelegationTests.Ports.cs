using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class RegionDelegationTests
{
    private static readonly TensorSpec Scalar = new(ScalarType.Float32, [1]);

    [Fact]
    public async Task MaximumBackwardGraphPreservesEveryOperandAndOutputInNativeExecution()
    {
        var steps = new List<RegionStep>();
        var outputs = new List<int>();
        var add = new TensorOperation(OperationKind.Add);
        var negate = new TensorOperation(OperationKind.Neg);
        for (int slot = 0; slot < Region.MaximumInputs; slot += 4)
        {
            int first = Region.MaximumInputs + steps.Count;
            steps.Add(new(add, [slot, slot + 1]));
            steps.Add(new(add, [slot + 2, slot + 3]));
            steps.Add(new(add, [first, first + 1]));
            steps.Add(new(negate, [first + 2]));
            outputs.Add(first + 3);
        }
        outputs.Reverse();
        var program = new Region(Enumerable.Repeat(Scalar, Region.MaximumInputs).ToArray(),
            steps, outputs, 1 << 20) { Phase = RegionPhase.Backward };
        Assert.Equal(Region.MaximumSteps, program.Steps.Length);
        Assert.Equal(Region.MaximumOutputs, program.Outputs.Length);
        var inputs = Enumerable.Range(0, program.InputCount).Select(i => BitConverter.GetBytes((float)i)).ToArray();
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        int calls = 0, performed = 0;
        var result = await RegionBatch.ExecuteAsync(program, inputs, new(), 32, 4 << 20, .1m, 3.2m,
            (part, data, package, ct) =>
            {
                ++calls;
                Assert.Equal(RegionPhase.Backward, part.Phase);
                Assert.Equal("backward", package.Workload.Phase);
                Assert.Equal(WorkerEngineProfileDto.PortableRegionProfile, package.Workload.PortableProfile);
                var restored = PortableRegionGraph.Read(package.Graph, ct);
                Assert.Equal(part.Phase, restored.Phase);
                Assert.Equal(part.InputCount, restored.InputCount);
                Assert.Equal(part.Outputs.Length, restored.Outputs.Length);
                Assert.Equal(RegionSourceDigests.MaximumPorts, part.InputCount);
                Assert.Equal(32, part.Outputs.Length);
                foreach (var step in part.Steps) Assert.Equal(performed++, step.SourceIndex);
                return Task.FromResult(cpu.Execute(part, data, new(Processor.Cpu, false), ct));
            }, default);
        Assert.Equal(Region.MaximumSteps, performed);
        Assert.Equal(32, calls);
        Assert.Equal(Region.MaximumOutputs, result.Tensors.Length);
        for (int i = 0; i < result.Tensors.Length; ++i)
            Assert.Equal(-((Region.MaximumOutputs - i - 1) * 16f + 6f), BitConverter.ToSingle(result.Tensors[i]));
    }

    private static Region WideChain(RegionPhase phase)
    {
        var negate = new TensorOperation(OperationKind.Neg);
        var steps = Enumerable.Range(0, 257).Select(i => new RegionStep(negate, [i])).ToArray();
        return new Region([Scalar], steps, Enumerable.Range(1, steps.Length).Reverse().ToArray(), 4096)
            { Phase = phase };
    }

    [Fact]
    public async Task TerminalOutputsCanFeedLaterSlicesAndRemainInOriginalOrder()
    {
        var region = WideChain(RegionPhase.Forward);
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var completed = new List<int>();
        var batch = await RegionBatch.ExecuteAsync(region, [BitConverter.GetBytes(2f)], new(), 3, 1 << 20,
            .05m, .15m, (part, data, package, ct) =>
            {
                Assert.Equal(2f, BitConverter.ToSingle(Assert.Single(data)));
                Assert.Equal("forward", package.Workload.Phase);
                completed.Add(part.Steps.Length);
                return Task.FromResult(cpu.Execute(part, data, new(Processor.Cpu, false), ct));
            }, default);
        Assert.Equal([128, 128, 1], completed);
        for (int i = 0; i < 257; i++)
            Assert.Equal(i % 2 == 0 ? -2f : 2f, BitConverter.ToSingle(batch.Tensors[i]));
    }

    [Theory]
    [InlineData("calls")]
    [InlineData("operations")]
    [InlineData("bytes")]
    [InlineData("phase")]
    [InlineData("input")]
    [InlineData("arity")]
    public async Task WideProgramsFailBeforeAnyUploadWhenAnEntirePlanIsNotAllowed(string limit)
    {
        using var worker = ReuseScheduler();
        using var http = worker.CreateClient();
        var api = new RegionApi(http, () => "test-only", worker);
        var limits = new RegionQuoteRequest(limit == "calls" ? 2 : 3, limit == "bytes" ? 1024 : 1 << 20, 60, Scope)
            { TrainingPhases = true };
        var offer = await api.QuoteAsync(RunTarget.Network, limits, default);
        await using var session = offer.Accept(Scope, RunTarget.Network, 0,
            limit == "operations" ? 256 : 257, _ => Assert.Fail(), default);
        var program = WideChain(limit == "phase" ? RegionPhase.Backward : RegionPhase.Forward);
        if (limit == "arity")
            program = new Region(Enumerable.Repeat(Scalar, 129).ToArray(),
                [new(new TensorOperation(OperationKind.Sum), [.. Enumerable.Range(0, 129)])], [129], 4096)
                { Phase = RegionPhase.Forward };
        var inputs = Enumerable.Repeat(BitConverter.GetBytes(2f), program.InputCount).ToArray();
        if (limit == "input") inputs[0] = [1];
        void Submit() => session.Execute(program, inputs, session.Policy, default);
        if (limit is "phase" or "arity") Assert.Throws<NotSupportedException>(Submit);
        else if (limit == "input") Assert.Throws<InvalidDataException>(Submit);
        else Assert.Throws<RegionLimitException>(Submit);
        Assert.Equal(0, worker.Uploads);
        Assert.Equal(0, worker.Calls);
        Assert.Empty(worker.Submissions);
    }

    [Fact]
    public async Task RemainingPriceAndFinalByteAreCheckedBeforeTheFirstPhysicalGrant()
    {
        var program = WideChain(RegionPhase.Forward);
        var graphs = new RegionGraphCache();
        var (parts, _) = RegionPlanner.SplitForPorts(program, RegionSourceDigests.MaximumPorts, default);
        long bytes = parts.Select(p => RegionPackage.Describe(p.Program, graphs, default))
            .Sum(p => p.UploadBytes + p.DownloadBytes);
        Task<RegionResult> Execute(decimal budget, long transfer) =>
            RegionBatch.ExecuteAsync(program, [BitConverter.GetBytes(1f)], graphs, 3, transfer, .1m, budget,
                (_, _, _, _) => throw new InvalidOperationException("Unexpected partial commitment."), default);
        await Assert.ThrowsAsync<RegionLimitException>(() => Execute(.299999999999m, bytes));
        await Assert.ThrowsAsync<RegionLimitException>(() => Execute(.3m, bytes - 1));
    }

    [Fact]
    public async Task CenteredMomentsAtTheBoundaryStartTheNextGrantTogether()
    {
        var negate = new TensorOperation(OperationKind.Neg);
        var steps = Enumerable.Range(0, 127).Select(_ => new RegionStep(negate, [0])).ToList();
        steps.Add(new(new StatisticalReduction(OperationKind.Variance, [1], false, 1), [1]));
        steps.Add(new(new StatisticalReduction(OperationKind.Variance, [1], false, 1, returnMean: true), [1]));
        for (int i = 0; i < 127; i++) steps.Add(new(negate, [130]));
        var program = new Region([Scalar, new(ScalarType.Float32, [1, 3])], steps,
            Enumerable.Range(2, steps.Count).Reverse().ToArray(), 4096);
        byte[] source = [.. BitConverter.GetBytes(0f), .. BitConverter.GetBytes(2f), .. BitConverter.GetBytes(4f)];
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var sizes = new List<int>();
        var batch = await RegionBatch.ExecuteAsync(program, [BitConverter.GetBytes(1f), source], new(), 3, 1 << 20,
            .05m, .15m, (part, data, _, ct) =>
            {
                if (sizes.Count == 1) Assert.True(part.IsPairedMean(1));
                sizes.Add(part.Steps.Length);
                return Task.FromResult(cpu.Execute(part, data, new(Processor.Cpu, false), ct));
            }, default);
        Assert.Equal([127, 128, 1], sizes);
        Assert.Equal(256, batch.Tensors.Length);
        for (int i = 0; i < batch.Tensors.Length; ++i)
            Assert.Equal(i switch { < 127 => -2f, 127 => 2f, 128 => 4f, _ => -1f }, BitConverter.ToSingle(batch.Tensors[i]));
    }

    [Fact]
    public void PairedSelectionAndReusableInputPositionsSurviveCuts()
    {
        var pair = new RankedSelection(0, 1);
        var negate = new TensorOperation(OperationKind.Neg);
        var steps = Enumerable.Range(0, 127).Select(_ => new RegionStep(negate, [0])).ToList();
        steps.Add(new(pair, [0]));
        steps.Add(new(pair.IndexResult(), [0]));
        var program = new Region([Scalar], steps, Enumerable.Range(1, steps.Count).ToArray(), 4096);
        var (parts, _) = RegionPlanner.SplitForPorts(program, 128, default);
        Assert.Equal(2, parts.Length);
        Assert.Equal(127, parts[0].Program.Steps.Length);
        Assert.True(parts[1].Program.IsPairedIndex(1));

        var add = new TensorOperation(OperationKind.Add);
        var repeated = new Region([Scalar, Scalar, Scalar],
            [new(add, [0, 1]), new(add, [2, 0])], [4, 3], 512);
        (parts, _) = RegionPlanner.SplitForPorts(repeated, 2, default);
        Assert.Equal([0, 1], parts[0].Inputs.ToArray());
        Assert.Equal([0, 2], parts[1].Inputs.ToArray());
        Assert.Equal([1, 0], parts[1].Program.Steps[0].Inputs.ToArray());
    }

    [Fact]
    public async Task PassThroughValuesStayOnTheSenderAndNeverAliasInputs()
    {
        var program = new Region(Enumerable.Repeat(Scalar, 129).ToArray(),
            [new(new TensorOperation(OperationKind.Neg), [0])], Enumerable.Range(0, 130).ToArray(), 1024);
        var inputs = Enumerable.Range(1, 129).Select(i => BitConverter.GetBytes((float)i)).ToArray();
        var result = await RegionBatch.ExecuteAsync(program, inputs, new(), 1, 1024, 0, 0,
            (part, data, _, _) =>
            {
                Assert.Single(part.Outputs);
                Assert.Same(inputs[0], Assert.Single(data));
                return Task.FromResult(new RegionResult([BitConverter.GetBytes(-1f)], default, default, []));
            }, default);
        Assert.Equal(130, result.Tensors.Length);
        Assert.Equal(-1f, BitConverter.ToSingle(result.Tensors[^1]));
        for (int i = 0; i < inputs.Length; ++i)
        {
            Assert.NotSame(inputs[i], result.Tensors[i]);
            Assert.Equal(inputs[i], result.Tensors[i]);
        }
    }

    [Fact]
    public async Task MissingPhysicalOutputCannotStartTheNextGrant()
    {
        var program = WideChain(RegionPhase.Forward);
        int calls = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            RegionBatch.ExecuteAsync(program, [BitConverter.GetBytes(1f)], new(), 3, 1 << 20, 0, 0,
                (_, _, _, _) =>
                {
                    ++calls;
                    return Task.FromResult(new RegionResult([], default, default, []));
                }, default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task InterruptedGrantStopsTheBatchBeforeConsumingAnotherReservation()
    {
        using var stop = new CancellationTokenSource();
        var program = WideChain(RegionPhase.Forward);
        int calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RegionBatch.ExecuteAsync(program, [BitConverter.GetBytes(1f)], new(), 3, 1 << 20, 0, 0,
                (_, _, _, _) =>
                {
                    ++calls;
                    stop.Cancel();
                    return Task.FromResult(new RegionResult([], default, default, []));
                }, stop.Token));
        Assert.Equal(1, calls);
    }
}
