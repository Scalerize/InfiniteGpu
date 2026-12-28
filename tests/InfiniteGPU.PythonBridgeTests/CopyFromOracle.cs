using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class CopyFromOracle
{
    internal const int Destinations = 2;
    private static FxTensor[] Inputs(bool resize = false) =>
    [
        new(FxElementType.Float32, [2, 2], MemoryMarshal.AsBytes(new float[] { 1, -0f, -1.5f, 9.25f }.AsSpan()).ToArray()),
        new(FxElementType.Float32, resize ? [3] : [2, 2], new byte[resize ? 12 : 16])
    ];

    private static FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));

    private static void Compare(FxTensor item, FxTensor[] inputs)
    {
        if (item.Type != FxElementType.Float32 || item.Shape is not [2, 2] ||
            !item.Data.AsSpan().SequenceEqual(inputs[0].Data) || inputs[1].Data.Any(x => x != 0))
            throw new InvalidDataException("A private copy changed the payload or mutated the caller.");
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        bool extra = schema.WritesState;
        var inputs = Inputs(schema.Name == "_copy_from_and_resize");
        var copy = new FxStep(FxOp.Aten, 0, Call: new(schema.Name, schema.Overload,
            extra ? [0, 2, 3] : [0, 2], new()));
        var graph = extra
            ? new FxRegion(0, 2, [Clone(1), Clone(1), copy, Clone(4)], [5])
            : new FxRegion(0, 2, [Clone(1), copy, Clone(3)], [4]);
        var binding = FxBinding.ForExecution(graph, inputs, 4096, false, default);
        if (!binding.Program.Steps.Any(s => s.Contract?.Schema == schema))
            throw new InvalidDataException("A private copy lost its declared signature.");
        binding.Program.ValidateReachability();
        Compare(new FxRegionExecutor(runtime, default, 4096).Execute(graph, inputs, default).Single(), inputs);
        Reject(graph with { Outputs = [2, graph.Outputs[0]] });
        Reject(graph with { Outputs = [extra ? 4 : 3] });
        var steps = graph.Steps.ToArray();
        steps[^2] = copy with { Call = copy.Call! with { Slots = extra ? [0, 1, 3] : [0, 1] } };
        Reject(graph with { Steps = steps });
        steps[^2] = copy with { Call = copy.Call! with { Arguments = new(new AtenFlag("non_blocking", true)) } };
        Reject(graph with { Steps = steps });

        void Reject(FxRegion plan)
        {
            try { _ = FxBinding.ForExecution(plan, inputs, 4096, false, default); }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("An observable or asynchronous copy was allowed.");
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
        foreach (var name in new[] { "_copy_from", "_copy_from_and_resize" })
        for (int extra = 0; extra < 2; ++extra)
        {
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var x = f.Invoke(graph, "placeholder", f.String("x"));
            var y = f.Invoke(graph, "placeholder", f.String("prototype"));
            nint Allocate() => f.Invoke(graph, "call_function", clone, f.Tuple([y]));
            var copy = f.Attr(f.Attr(aten, name), extra == 0 ? "default" : "out");
            var args = f.Tuple([x, Allocate()]);
            var options = f.Own(Api.PyDict_New());
            if (extra != 0 && Api.PyDict_SetItemString(options, "out", Allocate()) != 0) throw Frame.Failed();
            var value = f.Invoke(graph, "call_function", copy, args, options);
            var result = f.Invoke(graph, "call_function", clone, f.Tuple([value]));
            f.Invoke(graph, "output", f.Tuple([result]));
            var region = compiler.Read(f, name == "_copy_from" ? extra : 2 + extra, module).Region;
            var inputs = Inputs(name == "_copy_from_and_resize");
            int budget = 4096;
            // ATen implements _copy_from on MPS. Its synchronous CPU reference
            // writes the source into a private destination and returns that value.
            var prototype = codec.Write(inputs[1]);
            nint Target() => name == "_copy_from" ? f.Invoke(prototype, "clone") :
                f.Invoke(f.Invoke(prototype, "clone"), "resize_", f.Tuple([f.Integer(2), f.Integer(2)]));
            var reference = f.Invoke(Target(), "copy_", codec.Write(inputs[0]));
            if (extra != 0) reference = f.Invoke(Target(), "copy_", reference);
            Compare(codec.Read(reference, ref budget), inputs);
            Compare(executor.Execute(region, inputs, default).Single(), inputs);
        }
        Console.Error.WriteLine("PASS 4 synchronous private copies vs PyTorch CPU copy_ composition.");
    }
}
