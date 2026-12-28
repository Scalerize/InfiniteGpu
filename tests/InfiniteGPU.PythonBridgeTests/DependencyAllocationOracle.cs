using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class DependencyAllocationOracle
{
    private static FxTensor Input => new(FxElementType.Float32, [], BitConverter.GetBytes(-8.125f));

    internal static void Exercise(IRegionExecutor runtime)
    {
        var buffer = new FxStep(FxOp.Aten, -1, Call: new("_make_dep_token", "", [], new()));
        var write = new FxStep(FxOp.Aten, 0, Call: new("clone", "out", [0, 1], new()));
        var copy = new FxStep(FxOp.Aten, 2, Call: new("clone", "", [2], new()));
        var region = new FxRegion(0, 1, [buffer, write, copy], [3]);
        var binding = FxBinding.ForExecution(region, [Input], 4096, false, default);
        if (binding.Program.Steps.Length != 2 || binding.Program.Steps[0].Contract?.Schema?.Overload != "out" ||
            binding.Program.Steps.Any(s => s.Contract?.Schema?.Name != "clone"))
            throw new InvalidDataException("A dependency allocation escaped its private overwrite.");
        var result = new FxRegionExecutor(runtime, default, 4096).Execute(region, [Input], default).Single();
        if (result.Type != Input.Type || result.Shape.Length != 0 || !result.Data.AsSpan().SequenceEqual(Input.Data))
            throw new InvalidDataException("A scalar copy failed to initialize its whole destination.");
        Reject(region with { Outputs = [1, 3] });
        Reject(region with { Outputs = [2, 3] });
        Reject(region with { Steps = [buffer], Outputs = [1] });
        Reject(region with { Steps = [buffer, copy with { Input = 1, Call = copy.Call! with { Slots = [1] } }], Outputs = [2] });
        Reject(region with { Steps = [buffer, write, copy, new(FxOp.Aten, 1, Call: new("clone", "", [1], new()))],
            Outputs = [3, 4] });
        Reject(region, Input with { Shape = [1] });
        Reject(region, Input with { Type = FxElementType.Int32 });

        static void Reject(FxRegion graph, FxTensor? input = null)
        {
            try { _ = FxBinding.ForExecution(graph, [input ?? Input], 4096, false, default); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("A dependency allocation allowed a read before initialization.");
        }
    }

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var f = new Frame();
        var torch = f.Import("torch");
        var aten = f.Attr(f.Attr(torch, "ops"), "aten");
        var codec = new Tensors(f, torch);
        var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        var module = f.Invoke(f.Import("types"), "SimpleNamespace");
        Frame.Set(module, "graph", graph);
        var make = f.Attr(f.Attr(aten, "_make_dep_token"), "default");
        var clone = f.Attr(f.Attr(aten, "clone"), "default");
        var write = f.Attr(f.Attr(aten, "clone"), "out");
        var empty = f.Tuple([]);
        var placeholder = f.Invoke(graph, "placeholder", f.String("x"));
        var allocation = f.Invoke(graph, "call_function", make, empty);
        var named = f.Own(Api.PyDict_New());
        if (Api.PyDict_SetItemString(named, "out", allocation) != 0) throw Frame.Failed();
        var updated = f.Invoke(graph, "call_function", write, f.Tuple([placeholder]), named);
        var output = f.Invoke(graph, "call_function", clone, f.Tuple([updated]));
        f.Invoke(graph, "output", f.Tuple([output]));
        var program = new FxCompiler(f, torch).Read(f, 0, module).Region;
        var result = executor.Execute(program, [Input], default).Single();
        var tensor = codec.Write(Input);
        var native = f.Call(make);
        if (Api.PyDict_SetItemString(named, "out", native) != 0) throw Frame.Failed();
        var initialized = f.Own(Api.PyObject_Call(write, f.Tuple([tensor]), named));
        var independent = f.Call(clone, initialized);
        int budget = 4096;
        if (Frame.Int64(f.Invoke(initialized, "is_set_to", native)) != 1 ||
            Frame.Int64(f.Invoke(independent, "is_set_to", native)) != 0 ||
            result.Shape.Length != 0 || result.Type != Input.Type ||
            !codec.Read(independent, ref budget).Data.AsSpan().SequenceEqual(result.Data) ||
            !codec.Read(native, ref budget).Data.AsSpan().SequenceEqual(Input.Data))
            throw new InvalidDataException("Incorrect dependency allocation or scalar overwrite.");
        Console.Error.WriteLine("PASS private scalar dependency allocation and independent overwrite vs PyTorch.");
    }
}
