using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class SampleOracle
{
    // One extra transaction exercises two draws together. The local refusal
    // and replay checks below never ask the host to execute another region.
    internal const int NativeCalls = Calls + 1;

    internal static void Run(string runtime, string model, bool extended = false, bool initialization = false,
        bool sequences = false, bool adaptive = false)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var lifetime = new Frame();
        var torch = lifetime.Import("torch");
        var generator = lifetime.Attr(torch, "default_generator");
        var aten = lifetime.Attr(lifetime.Attr(torch, "ops"), "aten");
        var compiler = new FxCompiler(lifetime, torch);
        int calls = 0;
        var errors = new List<string>();
        foreach (var schema in AtenOperations.Signatures.Select(id => AtenOperations.Resolve(id.Name, id.Overload)!)
            .Where(s => initialization ? AtenOperations.IsInitializer(s) :
                AtenOperations.IsSample(s) && !AtenOperations.IsInitializer(s) &&
                AtenOperations.IsAdaptiveDraw(s.Name) == adaptive && Sequence(s) == sequences && Extended(s) == extended)
            .OrderBy(s => s.Signature, StringComparer.Ordinal))
        {
            try { Compare(schema); }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or NotSupportedException)
            {
                errors.Add($"{schema.Name}.{schema.Overload} {ex.Message}");
            }
        }
        if (errors.Count != 0) throw new InvalidDataException(string.Join(Environment.NewLine, errors));
        int targeted = adaptive ? AdaptiveCalls : sequences ? SequenceCalls : initialization ? InitializerCalls :
            extended ? DistributionCalls : Calls;
        if (calls != targeted) throw new InvalidDataException($"Expected {targeted} sample checks, got {calls}.");
        if (adaptive)
        {
            Console.Error.WriteLine($"PASS {calls} adaptive draws, {calls*Length} PyTorch CPU values and exact next generator states.");
            return;
        }
        if (initialization)
        {
            Console.Error.WriteLine($"PASS {calls} private FX initializers, {calls * Length} values and matching CPU generator states.");
            return;
        }
        if (sequences) CheckCachedNormal(torch, generator, executor);
        else if (extended) CheckVariableWidths(torch, generator, executor);
        else CheckTransaction(torch, generator, executor);
        Console.Error.WriteLine($"PASS {calls} exact FX signatures, {calls * Length} PyTorch CPU values " +
            "and matching next generator states, ordered draws, failure atomicity and replay.");

        void Compare(LibrarySchema schema)
        {
            using var f = new Frame();
            var sample = Sample(schema,true);
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var nodes = sample.Inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToList();
            var tensors = sample.Inputs.Select(codec.Write).ToList();
            var before = f.Invoke(generator, "get_state");
            foreach (var step in sample.Graph.Steps)
            {
                var call = step.Call!;
                var source = call.Resolve();
                var function = f.Attr(f.Attr(aten, source.Name), source.Overload == "" ? "default" : source.Overload);
                nint Invoke(List<nint> values, bool symbolic)
                {
                    var args = f.Tuple([]);
                    var kwargs = f.Own(Api.PyDict_New());
                    for (int i = 0; i < call.Slots.Length; ++i)
                        if (Api.PyDict_SetItemString(kwargs, source.Inputs[i].Name, values[call.Slots[i]]) != 0)
                            throw Frame.Failed();
                    ArithmeticOracle.SetKeywords(f, torch, kwargs, call);
                    return symbolic ? f.Invoke(graph, "call_function", function, args, kwargs)
                        : f.Own(Api.PyObject_Call(function, args, kwargs));
                }
                nodes.Add(Invoke(nodes, true));
                tensors.Add(Invoke(tensors, false));
            }
            f.Invoke(graph, "output", nodes[^1]);
            var compiled = compiler.Read(f, calls, module);
            if (!compiled.Region.Steps.Any(s => s.Call?.Name == schema.Name && s.Call.Overload == schema.Overload))
                throw new InvalidDataException("Lost the selected distribution overload.");
            int budget = 8192;
            var expected = codec.Read(tensors[^1], ref budget);
            var next = f.Invoke(generator, "get_state");
            f.Invoke(generator, "set_state", before);
            var actual = (AtenOperations.IsSample(schema)
                ? FxSampling.Execute(torch, compiled.Region, sample.Inputs, executor, default)
                : executor.Execute(compiled.Region, sample.Inputs, default)).Single();
            AssertState(f, torch, generator, next);
            calls++;
            if (actual.Type != expected.Type || !actual.Shape.SequenceEqual(expected.Shape) ||
                actual.Data.Length != expected.Data.Length) throw new InvalidDataException("Draw shape changed.");
            if (actual.Data.AsSpan().SequenceEqual(expected.Data)) return;
            if (actual.Type != FxElementType.Float32 ||
                !sample.Pure.Name.StartsWith("normal", StringComparison.Ordinal) &&
                !sample.Pure.Name.StartsWith("randn", StringComparison.Ordinal) &&
                sample.Pure.Name is not ("_standard_gamma" or "_sample_dirichlet"))
                throw new InvalidDataException("Draws do not match PyTorch.");
            var left = MemoryMarshal.Cast<byte, float>(expected.Data);
            var right = MemoryMarshal.Cast<byte, float>(actual.Data);
            for (int i = 0; i < left.Length; i++)
                if (!float.IsFinite(right[i]) || MathF.Abs(left[i] - right[i]) > 1e-5f)
                    throw new InvalidDataException($"Sample at {i}: expected {left[i]}, got {right[i]}.");
        }
    }

    private static void AssertState(Frame frame, nint torch, nint generator, nint expected)
    {
        if (Api.PyObject_IsTrue(frame.Invoke(torch, "equal", expected, frame.Invoke(generator, "get_state"))) != 1)
            throw new InvalidDataException("The next CPU generator state changed.");
    }

    private static void CheckCachedNormal(nint torch, nint generator, IFxExecutor executor)
    {
        using var f = new Frame();
        var before = f.Invoke(generator, "get_state");
        var reject = new Refusal();
        var normal = new FxStep(FxOp.Aten, 0, Call: new("log_normal", "", [0], new()));
        FxStep Permute(int n) => new(FxOp.Aten, -1, Call: new("randperm", "", [], new(new AtenInteger("n", n))));
        var template = new FxTensor(FxElementType.Float32, [17], new byte[17 * sizeof(float)]);
        var graph = new FxRegion(SequenceCalls, 1, [normal,Permute(43),normal,Permute(1)], [1,2,3,4]);
        try
        {
            FxSampling.Execute(torch, graph with { Steps = [normal,Permute(0),normal,Permute(1)] }, [template],reject,default);
            throw new InvalidOperationException("Accepted an unbounded permutation.");
        }
        catch (NotSupportedException) when (!reject.Called) { }
        AssertState(f,torch,generator,before);
        var codec = new Tensors(f,torch);
        var input = codec.Write(template);
        var aten = f.Attr(f.Attr(torch,"ops"),"aten");
        int budget = 8192;
        var reference = new[] {codec.Read(f.Invoke(aten,"log_normal",input),ref budget),
            codec.Read(f.Invoke(aten,"randperm",f.Integer(43)),ref budget),
            codec.Read(f.Invoke(aten,"log_normal",input),ref budget),
            codec.Read(f.Invoke(aten,"randperm",f.Integer(1)),ref budget)};
        var after = f.Invoke(generator,"get_state");
        var replay = new Replay(executor);
        for (int trial = 0; trial < 2; ++trial)
        {
            f.Invoke(generator,"set_state",before);
            var actual = FxSampling.Execute(torch,graph,[template],replay,default);
            AssertState(f,torch,generator,after);
            if (actual.Count != reference.Length ||
                !actual.Zip(reference).All(pair => pair.First.Data.AsSpan().SequenceEqual(pair.Second.Data)))
                throw new InvalidDataException("Cached normal draws or permutation order changed.");
        }
    }

    private static void CheckVariableWidths(nint torch, nint generator, IFxExecutor executor)
    {
        using var f = new Frame();
        var before = f.Invoke(generator, "get_state");
        var reject = new Refusal();
        var graph = new FxRegion(DistributionCalls, 1,
            [new(FxOp.Aten, 0, Call: new("bernoulli", "p", [0], new(new AtenNumber("p", .25)))),
             new(FxOp.Aten, 0, Call: new("bernoulli", "", [0], new()))], [1,2]);
        var input = new FxTensor(FxElementType.Float32, [5], MemoryMarshal.AsBytes(
            new float[] { 0, .125f, .5f, .875f, 1f }.AsSpan()).ToArray());
        var bad = input with { Data = input.Data.ToArray() };
        MemoryMarshal.Cast<byte,float>(bad.Data)[4] = float.NaN;
        try
        {
            FxSampling.Execute(torch, graph, [bad], reject, default);
            throw new InvalidOperationException("Accepted probabilities containing NaN.");
        }
        catch (InvalidDataException) when (!reject.Called) { }
        AssertState(f, torch, generator, before);
        var codec = new Tensors(f, torch);
        var source = codec.Write(input);
        int budget = 1024;
        var distribution = f.Attr(f.Attr(f.Attr(torch, "ops"), "aten"), "bernoulli");
        var p = f.Invoke(f.Import("builtins"), "float", f.String("0.25"));
        var first = codec.Read(f.Invoke(distribution, "p", source, p), ref budget);
        var second = codec.Read(f.Invoke(distribution, "default", source), ref budget);
        var next = f.Invoke(generator, "get_state");
        var recorder = new Replay(executor);
        for (int trial = 0; trial < 2; ++trial)
        {
            f.Invoke(generator, "set_state", before);
            var pair = FxSampling.Execute(torch, graph, [input], recorder, default);
            AssertState(f, torch, generator, next);
            if (!pair[0].Data.AsSpan().SequenceEqual(first.Data) || !pair[1].Data.AsSpan().SequenceEqual(second.Data))
                throw new InvalidDataException("Mixed floating-point sample widths changed stream order.");
        }
    }

    private static void CheckTransaction(nint torch, nint generator, IFxExecutor executor)
    {
        using var f = new Frame();
        var before = f.Invoke(generator, "get_state");
        var reject = new Refusal();
        FxStep Draw(int count) => new(FxOp.Aten, -1,
            Call: new("rand", "", [], new(new AtenIntegers("size", [count]))));
        var graph = new FxRegion(Calls, 0, [Draw(7), Draw(11)], [0, 1]);
        try
        {
            var bad = graph with { Steps = [Draw(7), Draw(-11)] };
            FxSampling.Execute(torch, bad, [], reject, default);
            throw new InvalidOperationException("Accepted a malformed second draw.");
        }
        catch (InvalidDataException) when (!reject.Called) { }
        AssertState(f, torch, generator, before);
        try
        {
            FxSampling.Execute(torch, graph, [], reject, default);
            throw new InvalidOperationException("The executor did not reject the request.");
        }
        catch (InvalidDataException) when (reject.Called) { }
        AssertState(f, torch, generator, before);
        var codec = new Tensors(f, torch);
        int budget = 4096;
        var expected = new[] { codec.Read(f.Invoke(torch, "rand", f.Integer(7)), ref budget),
            codec.Read(f.Invoke(torch, "rand", f.Integer(11)), ref budget) };
        var next = f.Invoke(generator, "get_state");
        f.Invoke(generator, "set_state", before);
        var replay = new Replay(executor);
        for (int i = 0; i < 2; i++)
        {
            f.Invoke(generator, "set_state", before);
            var result = FxSampling.Execute(torch, graph, [], replay, default);
            AssertState(f, torch, generator, next);
            if (result.Count != 2 || !result[0].Data.AsSpan().SequenceEqual(expected[0].Data) ||
                !result[1].Data.AsSpan().SequenceEqual(expected[1].Data))
                throw new InvalidDataException("Draws were reordered.");
        }
    }

    private sealed class Refusal : IFxExecutor
    {
        internal bool Called { get; private set; }

        public IReadOnlyList<FxTensor> Execute(FxRegion region, IReadOnlyList<FxTensor> inputs, CancellationToken ct)
        {
            Called = true;
            throw new InvalidDataException("Deliberate host refusal.");
        }
    }

    private sealed class Replay(IFxExecutor executor) : IFxExecutor
    {
        private IReadOnlyList<FxTensor>? _words;
        private IReadOnlyList<FxTensor>? _result;

        public IReadOnlyList<FxTensor> Execute(FxRegion region, IReadOnlyList<FxTensor> inputs, CancellationToken ct)
        {
            if (_words == null)
            {
                _words = inputs;
                return _result = executor.Execute(region, inputs, ct);
            }
            if (_words.Count != inputs.Count ||
                !_words.Zip(inputs).All(x => x.First.Data.AsSpan().SequenceEqual(x.Second.Data)))
                throw new InvalidDataException("Replay changed the random words.");
            return _result!;
        }
    }
}
