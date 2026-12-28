using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static class PlanChecks
{
    internal static void Run()
    {
        var plans = new FxPlanStore();
        var first = Plan(0, [new(FxOp.Square, 0)]);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            plans.Add(first, cancelled.Token);
            throw new InvalidDataException("A cancelled plan was retained.");
        }
        catch (OperationCanceledException) { }
        Reject(() => _ = plans[0]);
        Reject(() => _ = plans[-1]);
        Reject(() => plans.Add(Plan(1, first.Region.Steps), default));
        plans.Add(first, default);
        Reject(() => plans.Add(first, default));
        for (int i = 1; i < FxPlanStore.MaximumPlans; ++i)
            plans.Add(Plan(plans.NextId, first.Region.Steps), default);
        Reject(() => _ = plans.NextId);
        if (plans.Count != FxPlanStore.MaximumPlans || !ReferenceEquals(first, plans[0]))
            throw new InvalidDataException("A live callback changed its plan.");

        var receiver = new Receiver();
        var training = new FxRegionExecutor(receiver, default, 1024, training: true);
        var inference = new FxRegionExecutor(receiver, default, 1024);
        var x = new FxTensor(FxElementType.Float32, [1], BitConverter.GetBytes(3f));
        var seed = new FxTensor(FxElementType.Float32, [1], BitConverter.GetBytes(1f));
        foreach (int id in new[] { 0, 127, 128, 255, plans.Count - 1, (1 << 30) - 1 })
        {
            var region = id < plans.Count ? plans[id].Region : first.Region with { Id = id };
            Equal(inference.Execute(region, [x], default), 9, RegionPhase.Inference);
            var forward = training.Execute(FxGradients.Forward(region), [x], default);
            Equal(forward, 9, RegionPhase.Forward);
            var gradient = FxGradients.Backward(region, [x, forward[0]], [seed]);
            Equal(training.Execute(gradient.Region, gradient.Inputs, default), 6, RegionPhase.Backward);
            Reject(() => inference.Execute(gradient.Region, gradient.Inputs, default));
            Reject(() => gradient.Region.BackwardId());
            Reject(() => FxGradients.Backward(region with { Id = gradient.Region.Id }, [x, forward[0]], [seed]));
        }
        Reject(() => inference.Execute(first.Region with { Id = -1 }, [x], default));
        Reject(() => training.Execute(first.Region with { Id = -1 }, [x], default));
        CheckTransferLimits();
        CheckPipeLimits();
        CheckLongTrainingRegion(receiver, x, seed);

        // Share fixture objects to exercise the production charge without allocating
        // a real oversized graph. Both ceilings must preserve the previous plans.
        var simple = Exhaust(new(FxOp.Square, 0));
        var large = Exhaust(new(FxOp.Aten, 0,
            Call: new("reshape", "", [0], new(new AtenIntegers("shape", [1])))));
        if (simple.Count * 1024 != FxPlanStore.MaximumSteps || large.Count >= simple.Count || large.Count < 1)
            throw new InvalidDataException("The instruction and descriptor budgets were not independent.");
        Console.WriteLine($"PASS {plans.Count} retained FX plans, instruction and descriptor limits, cancellation, " +
            "phase isolation and real ORT CPU forward/backward across the 128-plan boundary.");

        void Equal(IReadOnlyList<FxTensor> values, float expected, RegionPhase phase)
        {
            if (receiver.LastPhase != phase || BitConverter.ToSingle(values.Single().Data) != expected)
                throw new InvalidDataException("An FX request used the wrong phase or returned an incorrect result.");
        }
    }

    private static void CheckLongTrainingRegion(Receiver receiver, FxTensor input, FxTensor seed)
    {
        const int length = TensorRegion.MaximumOutputs;
        var worker = new FxRegionExecutor(receiver, default, FxBinding.DesktopRegionBytes, training: true);
        var steps = Enumerable.Range(0, length).Select(i => new FxStep(FxOp.Neg, i)).ToArray();
        var region = new FxRegion(901, 1, steps, [length]);
        var forward = worker.Execute(FxGradients.Forward(region), [input], default);
        if (forward.Count != length || receiver.LastPhase != RegionPhase.Forward)
            throw new InvalidDataException("A saved value was dropped.");
        for (int i = 0; i < forward.Count; i++)
            if (BitConverter.ToSingle(forward[i].Data) != (i % 2 == 0 ? -3f : 3f))
                throw new InvalidDataException("Incorrect long forward pass.");
        var reverse = FxGradients.Backward(region, [input, .. forward], [seed]);
        var gradient = worker.Execute(reverse.Region, reverse.Inputs, default).Single();
        if (reverse.Region.Steps.Count != length || receiver.LastPhase != RegionPhase.Backward ||
            !gradient.Data.AsSpan().SequenceEqual(seed.Data))
            throw new InvalidDataException("Incorrect long backward pass.");
        try
        {
            FxGradients.Forward(region with { Steps = [.. steps, new(FxOp.Neg, length)], Outputs = [length + 1] });
            throw new InvalidDataException("Forward state exceeded the output port budget.");
        }
        catch (NotSupportedException) { }
        Console.WriteLine($"PASS {length} saved forward values and {length} backward steps on CPU, next value refused.");
    }

    private static void CheckTransferLimits()
    {
        // Two small vectors can imply a large output. Never materialize it in these tests.
        static FxTensor[] Vectors(int m, int n) =>
        [
            new(FxElementType.Float32, [m, 1], new byte[m * sizeof(float)]),
            new(FxElementType.Float32, [1, n], new byte[n * sizeof(float)])
        ];
        var product = new FxStep(FxOp.MatMul, 0, 1);
        var projection = new FxRegion(128, 2, [product, new(FxOp.Mean, 2)], [3]);
        var inputs = Vectors(3072, 3072);
        var plan = FxBinding.ForExecution(projection, inputs, FxBinding.DesktopRegionBytes, false, default);
        if (plan.Program.TensorBytes <= FxTensor.MaximumBytes || plan.Program.Phase != RegionPhase.Inference)
            throw new InvalidDataException("The graph workspace and transfer budgets were not independent.");
        var caller = new FxRegionExecutor(new Forbidden(), default, FxBinding.DesktopRegionBytes);
        var training = new FxRegionExecutor(new Forbidden(), default, FxBinding.DesktopRegionBytes, training: true);
        Reject(() => caller.Execute(projection with { Outputs = [2] }, inputs, default));
        Reject(() => caller.Execute(projection with { Steps = [product, product], Outputs = [2, 3] },
            Vectors(2048, 2049), default));
        Reject(() => caller.Execute(projection, Vectors(6000, 6000), default));
        // The output alone fits exactly. Saving it together with its inputs would not.
        var exact = projection with { Steps = [product], Outputs = [2] };
        var square = Vectors(4096, 2048);
        var bound = FxBinding.ForExecution(exact, square, FxBinding.DesktopRegionBytes, false, default);
        if (bound.Program.Values[^1].Bytes != FxTensor.MaximumBytes)
            throw new InvalidDataException("A valid tensor at the transfer boundary was rejected.");
        Reject(() => training.Execute(exact, square, default));
        // Saved tensors fit alone. Their cotangent, or the broadcast ones of a
        // reduction, can still exceed the budget read by autograd in backward.
        foreach (var source in new[] { exact, projection })
        {
            var fitting = FxBinding.ForExecution(FxGradients.Forward(source), Vectors(2047, 2047),
                FxBinding.DesktopRegionBytes, true, default);
            FxGradients.CheckBackwardBudget(source, fitting);
            var oversized = FxBinding.ForExecution(FxGradients.Forward(source), Vectors(2048, 2048),
                FxBinding.DesktopRegionBytes, true, default);
            Reject(() => FxGradients.CheckBackwardBudget(source, oversized));
        }
    }

    private static void CheckPipeLimits()
    {
        var scalar = new FxTensor(FxElementType.Float32, [], BitConverter.GetBytes(0f));
        var host = new FxRegionExecutor(new Forbidden(), default, FxBinding.DesktopRegionBytes);
        // A small scalar followed by a full-sized tensor exceeds the aggregate limit.
        // The large tensor has no body. A reader trying to fetch it would hit EOF.
        using var request = Frame([0x01584649, 1, 9, 2, 1, 1, (int)FxOp.Add, 0, 1, 0, 2], large: true);
        RejectQuota(() => FxPipeBroker.ServeAsync(request, Stream.Null, host, 1, default).GetAwaiter().GetResult());
        using var response = Frame([0x01584652, 1, 9, 2], large: true);
        RejectQuota(() => new FxPipeExecutor(Stream.Null, response).Execute(
            new(9, 1, [new(FxOp.Abs, 0), new(FxOp.Neg, 0)], [1, 2]), [scalar], default));

        // The outgoing budget counts each serialized occurrence. Reuse a single small
        // buffer to test an exact-limit request and one extra scalar without a large allocation.
        const int block = 64 << 10;
        var sample = new FxTensor(FxElementType.Float32, [block / sizeof(float)], new byte[block]);
        var chunks = Enumerable.Repeat(sample, FxTensor.MaximumBytes / block).ToArray();
        var region = new FxRegion(9, chunks.Length, [new(FxOp.Sum, 0)], [chunks.Length]);
        using var accepted = Frame([0x01584652, 1, 9, 1], large: false);
        var result = new FxPipeExecutor(Stream.Null, accepted).Execute(region, chunks, default);
        if (BitConverter.ToSingle(result.Single().Data) != 0) throw new InvalidDataException("Invalid FX reply.");
        RejectQuota(() => new FxPipeExecutor(Stream.Null, Stream.Null).Execute(
            region with { InputCount = chunks.Length + 1, Outputs = [chunks.Length + 1] }, [.. chunks, scalar], default));
        Console.WriteLine("PASS FX payload boundary, oversized requests and replies rejected before tensor allocation.");

        static MemoryStream Frame(ReadOnlySpan<int> header, bool large)
        {
            var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            foreach (int word in header) writer.Write(word);
            writer.Write((int)FxElementType.Float32);
            for (int i = 0; i < 9; ++i) writer.Write(0);
            writer.Write(0f);
            if (large)
            {
                writer.Write((int)FxElementType.Float32);
                writer.Write(1);
                writer.Write(FxTensor.MaximumBytes / sizeof(float));
                for (int i = 0; i < 7; ++i) writer.Write(0);
            }
            stream.Position = 0;
            return stream;
        }

        static void RejectQuota(Action action)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            try { action(); }
            catch (InvalidDataException ex) when (ex.Message == "FX payload exceeds quota.")
            {
                if (GC.GetAllocatedBytesForCurrentThread() - before >= FxTensor.MaximumBytes)
                    throw new InvalidOperationException("The refused FX tensor was already allocated.");
                return;
            }
            throw new InvalidOperationException("Oversized FX payload accepted.");
        }
    }

    private sealed class Forbidden : IRegionExecutor
    {
        public RegionResult Execute(TensorRegion region, IReadOnlyList<byte[]> inputs, ExecutionPolicy policy,
            CancellationToken cancellation) => throw new InvalidOperationException("An oversized graph reached a provider.");
    }

    private static FxPlan Plan(int id, IReadOnlyList<FxStep> steps) =>
        new(new(id, 1, steps, [steps.Count]), 1, [0], false);

    private static FxPlanStore Exhaust(FxStep step)
    {
        var plans = new FxPlanStore();
        var steps = Enumerable.Repeat(step, 1024).ToArray();
        while (plans.Count <= FxPlanStore.MaximumSteps / steps.Length)
        {
            int id = plans.NextId;
            try { plans.Add(Plan(id, steps), default); }
            catch (InvalidDataException)
            {
                if (plans.Count != id || plans[0].Region.Id != 0)
                    throw new InvalidDataException("Failed FX plan insertion corrupted the cache.");
                return plans;
            }
        }
        throw new InvalidDataException("A plan budget was ignored.");
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("An invalid FX plan or phase was accepted.");
    }

    private sealed class Receiver : IRegionExecutor
    {
        private readonly RegionRuntime _runtime = new([OrtRegionBackend.Cpu(1)]);
        public RegionPhase? LastPhase { get; private set; }

        public RegionResult Execute(TensorRegion region, IReadOnlyList<byte[]> inputs, ExecutionPolicy policy,
            CancellationToken cancellation)
        {
            LastPhase = region.Phase;
            return _runtime.Execute(region, inputs, policy, cancellation);
        }
    }
}
