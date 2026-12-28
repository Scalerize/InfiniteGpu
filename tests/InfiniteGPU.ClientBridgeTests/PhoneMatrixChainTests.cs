using System.Collections.Immutable;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Mobile.Bridge;
using InfiniteGPU.Mobile.Diagnostics.Vulkan;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Region = InfiniteGPU.Runtime.TensorRegion;

internal static class PhoneMatrixChainTests
{
    private const long Budget = 64L << 20;
    private static readonly ExecutionPolicy Automatic = new(null, true);

    // Include reversed slots and Add operands, a shared input and partial 8×8 groups.
    private static IEnumerable<Region> Programs()
    {
        yield return Chain(1, 2, 1, [], true);
        yield return Chain(9, 8, 8, null, false);
        yield return Chain(8, 8, 15, [1], false);
        yield return Chain(5, 3, 7, [7], true);
        yield return Chain(8, 15, 11, [1, 11], true);
        yield return Chain(17, 9, 8, [17, 1], true);
        yield return Chain(13, 7, 9, [13, 9], false);
        yield return Chain(24, 16, 32, [32], true);
        yield return Chain(16, 21, 24, null, true);
        var square = new TensorSpec(ScalarType.Float32, [13, 13]);
        yield return new([square], [new(new TensorOperation(OperationKind.MatMul), [0, 0]),
            new(new TensorOperation(OperationKind.Relu), [1])], [2], Budget);
    }

    private static Region Chain(int rows, int inner, int columns, long[]? bias, bool relu)
    {
        var inputs = new List<TensorSpec>();
        if (bias != null) inputs.Add(new(ScalarType.Float32, bias));
        inputs.Add(new(ScalarType.Float32, [inner, columns]));
        inputs.Add(new(ScalarType.Float32, [rows, inner]));
        int next = inputs.Count;
        var steps = new List<RegionStep>
        {
            new(new TensorOperation(OperationKind.MatMul), [next - 1, next - 2])
        };
        if (bias != null) steps.Add(new(new TensorOperation(OperationKind.Add), [0, next++]));
        if (relu) steps.Add(new(new TensorOperation(OperationKind.Relu), [next++]));
        return new(inputs, steps, [next], Budget);
    }

    private static byte[][] Inputs(Region region, int pass)
    {
        var values = new byte[region.InputCount][];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = new byte[region.Values[i].Bytes];
            var data = MemoryMarshal.Cast<byte, float>(values[i]);
            for (int j = 0; j < data.Length; j++) data[j] = ((j * 17 + 3 * i + pass * 11) % 29 - 14) / 8f;
        }
        return values;
    }

    internal static void CheckSelection()
    {
        var cpu = OrtRegionBackend.Cpu(1);
        Check(RegionCalibration.MeasureMatrixChain(new(cpu, Budget), Automatic, default) is
            { Supported: true, InputBytes: 3712, OutputBytes: 3072 });
        foreach (var original in Programs())
        {
            var graph = PortableRegionGraph.Read(PortableRegionGraph.Compile(original, default), default);
            Check(MatrixLayout.Read(graph).InputCount == original.InputCount);
            using var program = cpu.Bind(graph).Compile(graph, default);
            Check(program.Run(Inputs(graph, 1), default).Single().Length == graph.Values[^1].Bytes);
        }
        var region = Chain(5, 3, 7, [7], true);
        var duplicate = new Region(region.Values.Take(3).ToArray(), region.Steps, [4, 5], Budget);
        try { MatrixLayout.Read(duplicate); throw new Exception("Intermediate output was dropped."); }
        catch (NotSupportedException) { }
        var inputs = Inputs(region, 3);
        var delayed = new CheckedBackend(new(Processor.Cpu, "reference"), Fault.Delay);
        var accelerator = new CheckedBackend(new(Processor.Npu, "test", 2), Fault.None);
        var policy = new KernelLimits(1, false, true);
        var ungranted = new PhoneAcceleration([accelerator.Target with { Index = 1 }], (_, _) => [accelerator], () => true);
        Check(ungranted.TryExecute(region, inputs, policy, default, delayed) == null && accelerator.Calls == 0);
        Check(RegionCalibration.MeasureMatrixChain(new(accelerator, 1), Automatic, default).Status == ProbeStatus.InsufficientMemory);
        try
        {
            RegionCalibration.MeasureMatrixChain(new(accelerator, Budget), new(null, false), default);
            throw new Exception("An unapproved device was probed.");
        }
        catch (RegionUnavailableException) { }
        Check(accelerator.Calls == 0);
        foreach (var fault in new[] { Fault.OmitRelu, Fault.Mutate, Fault.WrongIndex, Fault.LastIndex })
        {
            var bad = new CheckedBackend(accelerator.Target, fault);
            Check(!RegionCalibration.MeasureMatrixChain(new(bad, Budget), Automatic, default).Supported);
            var routing = new PhoneAcceleration([bad.Target], (_, _) => [bad], () => true);
            Check(routing.TryExecute(region, inputs, policy, default, delayed) == null);
        }
        var route = new PhoneAcceleration([accelerator.Target], (_, _) => [accelerator], () => true);
        var result = route.TryExecute(region, inputs, policy, default, delayed);
        Check(accelerator.Calls == 4 && result?.ObservedTarget == accelerator.Target &&
            result.Attempts is [{ StepCount: 3, InputBytes: 172, OutputBytes: 140 }]);
        using var oracle = cpu.Bind(region).Compile(region, default);
        Check(oracle.Run(inputs, default).Single().AsSpan().SequenceEqual(result!.Tensors.Single()));
        var lostPlacement = new CheckedBackend(accelerator.Target, Fault.RealInput);
        var lost = new PhoneAcceleration([lostPlacement.Target], (_, _) => [lostPlacement], () => true);
        try
        {
            lost.TryExecute(region, inputs, policy, default, delayed);
            throw new Exception("Lost placement on the actual dispatch was silently accepted or replayed.");
        }
        catch (InvalidDataException) { Check(lostPlacement.Calls == 4); }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            RegionCalibration.MeasureMatrixChain(new(accelerator, Budget), Automatic, cancelled.Token);
            throw new Exception("Cancelled measurement was dispatched.");
        }
        catch (OperationCanceledException) { }
        Check(accelerator.Calls == 4);
        VerifyRetainedProgram(region, inputs, delayed, policy);
        Console.WriteLine("PASS 10 portable FP32 matrix variants, exact CPU oracle and synthetic NPU policy checks. " +
            "Rejected omitted ReLU, mutation, wrong index, absent grant, budget and cancellation.");
    }

    private static void VerifyRetainedProgram(Region region, byte[][] inputs, IRegionBackend cpu, KernelLimits policy)
    {
        using var session = new OrtRegionSession(OrtRegionBackend.Cpu(1), 1, Budget);
        var target = new TimedSession(session);
        var choice = new PhoneAcceleration([target.Target], (_, _) => [target], () => true);
        Check(target.CanRetain(region, default));
        Check(choice.TryExecute(region, inputs, policy, default, cpu) == null);
        Check(session.CachedPrograms == 1 && session.CacheHits == 0 && target.Calls == 0);
        var result = choice.TryExecute(region, inputs, policy, default, cpu);
        Check(result?.ObservedTarget == target.Target && target.Calls == 4);
        Check(session.CacheHits == 1 && session.CachedPrograms == 1);
        Console.WriteLine("PASS expensive cold compile returned to private ORT cache, warm borrow qualified and " +
            "dispatched once with synthetic accelerator timing.");
    }

    // Real scoped cache, simulated accelerator and cold compilation delay. A rejected candidate
    // must release its borrow normally, without poisoning the next independent request.
    private sealed class TimedSession(OrtRegionSession cache) : IRegionProgramCache
    {
        public ExecutionTarget Target => new(Processor.Npu, "test", 2);
        public int Calls { get; private set; }
        public bool CanRetain(Region graph, CancellationToken ct) => cache.CanRetain(graph, ct);
        public ICompiledRegion Compile(Region graph, CancellationToken ct)
        {
            long hits = cache.CacheHits;
            var compiled = cache.Compile(graph, ct);
            if (cache.CacheHits == hits) Thread.Sleep(65);
            return new Borrow(this, compiled);
        }

        private sealed class Borrow(TimedSession owner, ICompiledRegion compiled) : ICompiledRegion
        {
            public ExecutionTarget? ObservedTarget => owner.Target;
            public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken ct)
            {
                owner.Calls++;
                return compiled.Run(inputs, ct);
            }
            public void Dispose() => compiled.Dispose();
        }
    }

    internal static async Task CheckRoutedGpuAsync(PhoneAcceleration acceleration, KernelLimits policy)
    {
        var source = Chain(253, 256, 259, [259], true);
        var graph = PortableRegionGraph.Read(PortableRegionGraph.Compile(source, default), default);
        var inputs = Inputs(graph, 7);
        using var oracle = OrtRegionBackend.Cpu(1).Bind(graph).Compile(graph, default);
        var expected = oracle.Run(inputs, default).Single();
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var result = await PhoneKernel.ExecuteAsync(graph, inputs, policy, acceleration, default);
        var total = System.Diagnostics.Stopwatch.GetElapsedTime(start);
        Check(policy.Gpu && result.Target.Processor is Processor.Cpu or Processor.Gpu &&
            result.ObservedTarget == result.Target && result.Tensors.Single().AsSpan().SequenceEqual(expected));
        Console.WriteLine($"PASS portable MatMul 253×256×259 with bias and ReLU, {expected.Length} B exact " +
            $"on {result.Target.Processor}, {total.TotalMilliseconds:F3} ms including qualification.");
    }

    internal static async Task CheckGpuAsync(VulkanMatrixBackend gpu, Func<uint[], Task> validate)
    {
        foreach (var original in Programs())
        {
            var graph = PortableRegionGraph.Read(PortableRegionGraph.Compile(original, default), default);
            var layout = MatrixLayout.Read(graph);
            await validate(layout.Code());
            using var oracle = OrtRegionBackend.Cpu(1).Bind(graph).Compile(graph, default);
            using var session = gpu.Compile(graph, default);
            for (int pass = 0; pass < 3; pass++)
            {
                var inputs = Inputs(graph, pass);
                var expected = oracle.Run(inputs, default).Single();
                var actual = session.Run(inputs, default).Single();
                Check(actual.AsSpan().SequenceEqual(expected) && session.ObservedTarget == gpu.Target);
                var originals = Inputs(graph, pass);
                for (int i = 0; i < inputs.Length; ++i) Check(inputs[i].AsSpan().SequenceEqual(originals[i]));
            }
            if (layout.Bias >= 0)
            {
                var invalid = Inputs(graph, 1);
                invalid[layout.Bias] = [];
                try { session.Run(invalid, default); throw new Exception("Short bias accepted."); }
                catch (InvalidDataException) { }
            }
            Console.WriteLine($"PASS validated SPIR-V, Vulkan {layout.Rows}×{layout.Inner}×{layout.Columns}, " +
                $"bias={layout.Broadcast}, ReLU={layout.Relu}, three exact FP32 comparisons.");
        }
    }

    private static void Check(bool success, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(success))]
        string? check = null)
    {
        if (!success) throw new InvalidDataException("Failed matrix-chain assertion: " + check);
    }

    private enum Fault { None, Delay, Mutate, OmitRelu, WrongIndex, LastIndex, RealInput }

    // Deliberate simulated placement. The external observer exercises Vulkan separately.
    private sealed class CheckedBackend(ExecutionTarget target, Fault fault) : IRegionBackend
    {
        public ExecutionTarget Target => target;
        public int Calls { get; private set; }
        public ICompiledRegion Compile(Region graph, CancellationToken ct)
        {
            if (fault == Fault.OmitRelu)
                graph = new(graph.Values.Take(graph.InputCount).ToArray(), graph.Steps.Take(2).ToArray(),
                    [graph.InputCount + 1], Budget);
            return new CheckedSession(this, fault, OrtRegionBackend.Cpu(1).Bind(graph).Compile(graph, ct));
        }

        private sealed class CheckedSession(CheckedBackend owner, Fault mode, ICompiledRegion cpu) : ICompiledRegion
        {
            public ExecutionTarget? ObservedTarget { get; private set; }
            private int _calls;
            public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken ct)
            {
                owner.Calls++;
                _calls++;
                if (mode == Fault.Delay) Thread.Sleep(12);
                var output = cpu.Run(inputs, ct);
                if (mode == Fault.Mutate) inputs[0][0] ^= 1;
                ObservedTarget = mode == Fault.WrongIndex || mode == Fault.LastIndex && _calls == 3 ||
                    mode == Fault.RealInput && _calls == 4
                    ? owner.Target with { Index = owner.Target.Index + 1 } : owner.Target;
                return output;
            }
            public void Dispose() => cpu.Dispose();
        }
    }
}
