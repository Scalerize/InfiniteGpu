using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ResetOracle
{
    internal const int Mutations = 1, Destinations = 1, Count = 3;
    private static FxTensor Input() => new(FxElementType.Float32, [2, 2], [.. Enumerable.Repeat((byte)1, 16)]);

    private static void Compare(FxTensor item)
    {
        if (item.Type != FxElementType.Float32 || item.Shape is not [0] || item.Data.Length != 0)
            throw new InvalidDataException("Unexpected nonempty result of set().");
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var input = Input();
        var plain = new FxStep(FxOp.Aten, 0, Call: new("set", "", [0], new()));
        var call = schema.Inputs[^1].Out
            ? new FxStep(FxOp.Aten, 0, Call: new("set", "out", [0, 1], new()))
            : new FxStep(FxOp.Aten, 1, Call: new("set_", "", [1], new()));
        var plan = schema.WritesState
            ? new FxRegion(0, 1, [new(FxOp.Aten, 0, Call: new("clone", "", [0], new())), call,
                new(FxOp.Aten, 2, Call: new("clone", "", [2], new(new AtenText("memory_format", "contiguous_format"))))], [3])
            : new FxRegion(0, 1, [plain], [1]);
        var binding = FxBinding.ForExecution(plan, [input], 4096, false, default);
        if (!binding.Program.Steps.Any(s => s.Contract?.Schema == schema) || !binding.Program.HasVariableOutputs)
            throw new InvalidDataException("Reset lost its source or output constraint.");
        Compare(new FxRegionExecutor(runtime, default, 4096).Execute(plan, [input], default).Single());
        try { binding.ValidateOutputs([new(FxElementType.Float32, [1], new byte[4])]); }
        catch (InvalidDataException)
        {
            if (!schema.WritesState) return;
            try { _ = FxBinding.ForExecution(plan with { Outputs = [1, 3] }, [input], 4096, false, default); }
            catch (NotSupportedException) { return; }
            throw new InvalidDataException("An erased storage destination escaped.");
        }
        throw new InvalidDataException("A forged nonempty storage reset was accepted.");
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
        var compiler = new FxCompiler(f, torch);
        var codec = new Tensors(f, torch);
        var clone = f.Attr(f.Attr(aten, "clone"), "default");
        int calls = 0;
        foreach (var (name, overload) in new[] { ("set", "default"), ("set_", "default"), ("set", "out") })
        {
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var operation = f.Attr(f.Attr(aten, name), overload);
            nint Evaluate(nint x, bool symbolic)
            {
                nint Invoke(nint function, nint arg, nint options)
                {
                    var args = f.Tuple([arg]);
                    return symbolic ? f.Invoke(graph, "call_function", function, args, options)
                        : f.Own(Api.PyObject_Call(function, args, options));
                }
                var blank = f.Own(Api.PyDict_New());
                if (name == "set" && overload == "default") return Invoke(operation, x, blank);
                var target = Invoke(clone, x, blank);
                var kwargs = f.Own(Api.PyDict_New());
                if (overload == "out" && Api.PyDict_SetItemString(kwargs, "out", target) != 0) throw Frame.Failed();
                var result = Invoke(operation, name == "set_" ? target : x, kwargs);
                var options = f.Own(Api.PyDict_New());
                if (Api.PyDict_SetItemString(options, "memory_format", f.Attr(torch, "contiguous_format")) != 0)
                    throw Frame.Failed();
                return Invoke(clone, result, options);
            }
            var output = Evaluate(f.Invoke(graph, "placeholder", f.String("x")), true);
            f.Invoke(graph, "output", f.Tuple([output]));
            var program = compiler.Read(f, calls++, module).Region;
            var input = Input();
            var value = Evaluate(codec.Write(input), false);
            if (Frame.Int64(f.Invoke(value, "dim")) != 1 || Frame.Int64(f.Invoke(value, "numel")) != 0 ||
                f.Attr(value, "dtype") != f.Attr(torch, "float32")) throw new InvalidDataException();
            Compare(executor.Execute(program, [input], default).Single());
        }
        Console.Error.WriteLine("PASS 3 storage resets with rank-one empty outputs vs PyTorch.");
    }
}
