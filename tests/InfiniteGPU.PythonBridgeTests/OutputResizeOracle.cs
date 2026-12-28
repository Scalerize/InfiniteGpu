using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static class OutputResizeOracle
{
    internal const int Destinations = 1;
    internal const int Writes = 1;

    private static FxTensor Input() => new(FxElementType.Float32, [2, 3],
        MemoryMarshal.AsBytes(new float[] { 1, 2, -3, 0, -0f, 4 }.AsSpan()).ToArray());
    private static FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));

    private static FxRegion Program(LibrarySchema source, long[] size)
    {
        bool extra = source.Overload == "out";
        var attributes = new AtenArguments(new AtenIntegers("size", size), new AtenText("device", "cpu"));
        int[] slots = extra ? [0, 1] : source.WritesState ? [1] : [0];
        FxStep operation = new(FxOp.Aten, slots[0], Call: new(source.Name, source.Overload, slots, attributes));
        return source.WritesState
            ? new(0, 1, [Clone(0), operation, Clone(2)], [3])
            : new(0, 1, [operation, Clone(1)], [2]);
    }

    private static void Check(FxTensor x)
    {
        if (x.Type != FxElementType.Float32 || x.Shape is not [3, 2] || !x.Data.AsSpan().SequenceEqual(Input().Data))
            throw new InvalidDataException("A private change of shape changed the original bytes.");
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var input = Input();
        var graph = Program(schema, [3, 2]);
        var binding = FxBinding.ForExecution(graph, [input], 4096, false, default);
        binding.Program.ValidateReachability();
        if (!binding.Program.Steps.Any(s => s.Contract?.Schema == schema)) throw new InvalidDataException();
        var executor = new FxRegionExecutor(runtime, default, 4096);
        Check(executor.Execute(graph, [input], default).Single());
        foreach (long[] bad in new long[][] { [3, 3], [3, 1], [-1, 2] })
        {
            try { _ = FxBinding.ForExecution(Program(schema, bad), [input], 4096, false, default); }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException) { continue; }
            throw new InvalidDataException("An allocation change was allowed during metadata-only resizing.");
        }
    }

    internal static void Compare(nint torch, nint aten, FxCompiler compiler, List<string> failures)
    {
        foreach (var (name, overload) in AtenOperations.Signatures)
        {
            if (name is not ("_resize_output_" or "_resize_output")) continue;
            try
            {
                using var f = new Frame();
                nint graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
                nint module = f.Invoke(f.Import("types"), "SimpleNamespace");
                Frame.Set(module, "graph", graph);
                nint clone = f.Attr(f.Attr(aten, "clone"), "default");
                nint Copy(nint value) => f.Invoke(graph, "call_function", clone, f.Tuple([value]));
                var node = f.Invoke(graph, "placeholder", f.String("x"));
                nint source = name == "_resize_output_" ? Copy(node) : node;
                nint size = f.Tuple([f.Integer(3), f.Integer(2)]);
                nint device = f.Invoke(torch, "device", f.String("cpu"));
                nint options = f.Own(Api.PyDict_New());
                if (overload == "out" && Api.PyDict_SetItemString(options, "out", Copy(node)) != 0) throw Frame.Failed();
                var fn = f.Attr(f.Attr(aten, name), overload == "" ? "default" : overload);
                var projected = f.Invoke(graph, "call_function", fn, f.Tuple([source, size, device]), options);
                f.Invoke(graph, "output", Copy(projected));
                var plan = compiler.Read(f, 1, module);
                var binding = FxBinding.ForExecution(plan.Region, [Input()], 4096, false, default);
                binding.Program.ValidateReachability();
                // This internal operator is registered on Meta. Compare the CPU storage operation it wraps.
                var codec = new Tensors(f, torch);
                nint owned = f.Invoke(codec.Write(Input()), "clone");
                int budget = 1 << 20;
                Check(codec.Read(f.Invoke(owned, "resize_", size), ref budget));
            }
            catch (Exception error) when (SignatureEvidence.MayContinue(error))
            {
                failures.Add($"{name}.{overload} resize ({error.GetType().Name})");
            }
        }
    }
}
