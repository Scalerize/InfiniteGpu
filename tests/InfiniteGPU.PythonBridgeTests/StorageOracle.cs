using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class StorageOracle
{
    internal const int Mutations = 3, Destinations = 2, Count = 7;

    private static FxTensor[] Inputs() =>
    [
        new(FxElementType.Float32, [4], new byte[16]),
        new(FxElementType.Float32, [4], MemoryMarshal.AsBytes(new float[] { 1, -0f, 3.125f, -7.5f }.AsSpan()).ToArray())
    ];

    private static void Compare(FxTensor item, FxTensor[] inputs)
    {
        if (item.Type != FxElementType.Float32 || item.Shape is not [4] ||
            !item.Data.AsSpan().SequenceEqual(inputs[1].Data) || inputs[0].Data.Any(x => x != 0))
            throw new InvalidDataException("A fresh storage assignment changed an operand.");
    }

    private static FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        bool extra = schema.Inputs[^1].Out;
        bool offset = schema.Overload.Contains("storage_offset", StringComparison.Ordinal);
        var inputs = Inputs();
        var attributes = offset
            ? new AtenArguments(new AtenInteger("storage_offset", 0), new AtenIntegers("size", [4]),
                new AtenIntegers("stride", [1])) : new AtenArguments();
        var call = new FxAtenCall(schema.Name, schema.Overload, extra ? [3, 2, 4] : [3, 2], attributes);
        var assign = new FxStep(FxOp.Aten, 3, Call: call);
        var plan = extra
            ? new FxRegion(0, 2, [Clone(1), Clone(0), Clone(0), assign, Clone(5)], [6])
            : new FxRegion(0, 2, [Clone(1), Clone(0), assign, Clone(4)], [5]);
        var binding = FxBinding.ForExecution(plan, inputs, 4096, false, default);
        if (!binding.Program.Steps.Any(s => s.Contract?.Schema == schema)) throw new InvalidDataException();
        Compare(new FxRegionExecutor(runtime, default, 4096).Execute(plan, inputs, default).Single(), inputs);
        Reject(plan with { Outputs = [2, plan.Outputs[0]] });
        Reject(plan with { Outputs = [extra ? 5 : 4] });
        var steps = plan.Steps.ToArray();
        steps[^2] = assign with { Call = call with { Slots = extra ? [3, 1, 4] : [3, 1] } };
        Reject(plan with { Steps = steps });
        if (offset)
        {
            steps[^2] = assign with { Call = call with { Arguments = new(new AtenInteger("storage_offset", 1),
                new AtenIntegers("size", [4]), new AtenIntegers("stride", [1])) } };
            Reject(plan with { Steps = steps });
        }
        void Reject(FxRegion graph)
        {
            try { _ = FxBinding.ForExecution(graph, inputs, 4096, false, default); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("A non-private, offset or exported storage assignment was allowed.");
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
        var compiler = new FxCompiler(f, torch);
        var codec = new Tensors(f, torch);
        var clone = f.Attr(f.Attr(aten, "clone"), "default");
        int calls = 0;
        foreach (var (name, overload) in AtenOperations.Signatures)
        {
            if (name is not ("set" or "set_" or "set_data") ||
                AtenOperations.Resolve(name, overload) is not { } schema || !AtenOperations.IsPrivateStorage(schema)) continue;
            Console.Error.WriteLine($"Checking private assignment {name}.{overload}");
            var operation = f.Attr(f.Attr(aten, name), overload.Length == 0 ? "default" : overload);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var inputs = Inputs();
            nint Evaluate(nint x, nint y, bool symbolic)
            {
                nint Copy(nint value) => symbolic ? f.Invoke(graph, "call_function", clone, f.Tuple([value])) : f.Call(clone, value);
                var owned = Copy(y);
                var store = name == "set_data" ? owned : symbolic
                    ? f.Invoke(graph, "call_method", f.String("untyped_storage"), f.Tuple([owned]))
                    : f.Invoke(owned, "untyped_storage");
                var target = Copy(x);
                var kwargs = f.Own(Api.PyDict_New());
                if (schema.Inputs[^1].Out && Api.PyDict_SetItemString(kwargs, "out", Copy(x)) != 0) throw Frame.Failed();
                var args = overload.Contains("storage_offset", StringComparison.Ordinal)
                    ? f.Tuple([target, store, f.Integer(0), f.Tuple([f.Integer(4)]), f.Tuple([f.Integer(1)])])
                    : f.Tuple([target, store]);
                var result = symbolic ? f.Invoke(graph, "call_function", operation, args, kwargs)
                    : f.Own(Api.PyObject_Call(operation, args, kwargs));
                return Copy(name == "set_data" ? target : result);
            }
            var output = Evaluate(f.Invoke(graph, "placeholder", f.String("x")),
                f.Invoke(graph, "placeholder", f.String("y")), true);
            f.Invoke(graph, "output", f.Tuple([output]));
            var program = compiler.Read(f, calls++, module).Region;
            int budget = 1 << 20;
            Compare(codec.Read(Evaluate(codec.Write(inputs[0]), codec.Write(inputs[1]), false), ref budget), inputs);
            Compare(executor.Execute(program, inputs, default).Single(), inputs);
        }
        if (calls != Count) throw new InvalidDataException("Incomplete assignment coverage.");
        Console.Error.WriteLine($"PASS {calls} private storage assignments against native ATen.");
    }
}
