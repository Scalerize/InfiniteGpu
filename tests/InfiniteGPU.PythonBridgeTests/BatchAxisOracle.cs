using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class BatchAxisOracle
{
    private static readonly FxTensor Input = new(FxElementType.Float32, [2, 3, 2],
        MemoryMarshal.AsBytes(Enumerable.Range(1, 12).Select(i => (float)i).ToArray().AsSpan()).ToArray());

    private static void Check(FxTensor item)
    {
        float[] expected = [1, 2, 7, 8, 3, 4, 9, 10, 5, 6, 11, 12];
        if (item.Type != FxElementType.Float32 || item.Shape is not [3, 2, 2] ||
            !MemoryMarshal.Cast<byte, float>(item.Data.AsSpan()).SequenceEqual(expected))
            throw new InvalidDataException("A restored batch axis has a different order.");
    }

    private static void Contracts(FxRegion plan)
    {
        var binding = FxBinding.ForExecution(plan, [Input], 8192, false, default);
        if (binding.Program.Steps.Length != 3 ||
            binding.Program.Steps[0].Contract?.Schema?.Name != "_add_batch_dim" ||
            binding.Program.Steps[1].Contract?.Schema?.Name != "_remove_batch_dim")
            throw new InvalidDataException("The batched tensor scope lost a boundary.");
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var plan = new FxRegion(0, 1, [
            new(FxOp.Aten, 0, Call: new("_add_batch_dim", "", [0], new(new AtenInteger("batch_dim", 0), new AtenInteger("level", 1)))),
            new(FxOp.Aten, 1, Call: new("_remove_batch_dim", "", [1], new(new AtenInteger("level", 1),
                new AtenInteger("batch_size", 2), new AtenInteger("out_dim", 1)))),
            new(FxOp.Aten, 2, Call: new("clone", "", [2], new(new AtenText("memory_format", "contiguous_format"))))], [3]);
        Contracts(plan);
        Check(new FxRegionExecutor(runtime, default, 8192).Execute(plan, [Input], default).Single());
        try { _ = FxBinding.ForExecution(plan with { Outputs = [schema.Name == "_add_batch_dim" ? 1 : 2, 3] },
            [Input], 8192, false, default); }
        catch (NotSupportedException) { return; }
        throw new InvalidDataException("A batched alias escaped.");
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
        var enter = f.Attr(f.Attr(aten, "_add_batch_dim"), "default");
        var exit = f.Attr(f.Attr(aten, "_remove_batch_dim"), "default");
        var clone = f.Attr(f.Attr(aten, "clone"), "default");
        var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        var module = f.Invoke(f.Import("types"), "SimpleNamespace");
        Frame.Set(module, "graph", graph);
        var source = f.Invoke(graph, "placeholder", f.String("x"));
        var hidden = f.Invoke(graph, "call_function", enter, f.Tuple([source, f.Integer(0), f.Integer(1)]));
        var moved = f.Invoke(graph, "call_function", exit, f.Tuple([hidden, f.Integer(1), f.Integer(2), f.Integer(1)]));
        var options = f.Own(Api.PyDict_New());
        if (Api.PyDict_SetItemString(options, "memory_format", f.Attr(torch, "contiguous_format")) != 0) throw Frame.Failed();
        f.Invoke(graph, "output", f.Invoke(graph, "call_function", clone, f.Tuple([moved]), options));
        var plan = new FxCompiler(f, torch).Read(f, 1, module);
        Contracts(plan.Region);
        var tensors = new Tensors(f, torch);
        var value = f.Call(enter, tensors.Write(Input), f.Integer(0), f.Integer(1));
        var result = f.Call(exit, value, f.Integer(1), f.Integer(2), f.Integer(1));
        int budget = 8192;
        Check(tensors.Read(f.Invoke(result, "contiguous"), ref budget));
        Check(executor.Execute(plan.Region, [Input], default).Single());
        Console.Error.WriteLine("PASS 2 paired batch signatures through FX, native ATen and IPC.");
    }
}
