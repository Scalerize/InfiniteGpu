using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ReverseSliceOracle
{
    private static FxTensor Input()
    {
        float[] data = [1, -.5f, 4, 3, 5, -12, 0, 4.5f, 9.25f, 7];
        return new(FxElementType.Float32, [2, 5], MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
    }

    private static FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var parameters = new AtenArguments(new AtenInteger("dim", 1), new AtenInteger("start", 1),
            new AtenInteger("end", 4), new AtenInteger("step", 2));
        FxStep View(int root) => new(FxOp.Aten, root, Call: new("slice", "Tensor", [root], parameters));
        FxStep Restore(int view, int root) => new(FxOp.Aten, view,
            Call: new("slice_inverse", "", [view, root], parameters));
        var input = Input();
        var program = new FxRegion(0, 1, [View(0), Restore(1, 0), Clone(2)], [3]);
        var binding = FxBinding.ForExecution(program, [input], 4096, false, default);
        if (binding.Program.Steps.Length != 2 || !ReferenceEquals(binding.Program.Steps[0].Contract?.Schema, schema))
            throw new InvalidDataException("A paired reverse slice lost its source.");
        Verify(new FxRegionExecutor(runtime, default, 4096).Execute(program, [input], default).Single(), Input());
        Verify(input, Input());

        Reject(new(0, 2, [View(0), Restore(2, 1), Clone(3)], [4]));
        Reject(new(0, 1, [Clone(0), Restore(1, 0), Clone(2)], [3]));
        Reject(new(0, 1, [View(0), Restore(1, 0), Clone(2), Clone(1)], [3, 4]));
        Reject(new(0, 1, [View(0), Restore(1, 0), Clone(2), Clone(2)], [3, 4]));
        Reject(program with { Outputs = [1, 3] });
        Reject(program with { Outputs = [2, 3] });
        var changed = Restore(1, 0);
        changed = changed with { Call = changed.Call! with { Arguments = new() } };
        Reject(new(0, 1, [View(0), changed, Clone(2)], [3]));

        static void Reject(FxRegion region)
        {
            try { _ = FxBinding.ForExecution(region, [.. Enumerable.Range(0, region.InputCount).Select(_ => Input())],
                4096, false, default); }
            catch (NotSupportedException) { return; }
            throw new InvalidDataException("An inverse slice of a different or observable view was accepted.");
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
        var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        var module = f.Invoke(f.Import("types"), "SimpleNamespace");
        Frame.Set(module, "graph", graph);
        var codec = new Tensors(f, torch);
        var slice = f.Attr(f.Attr(aten, "slice"), "Tensor");
        var inverse = f.Attr(f.Attr(aten, "slice_inverse"), "default");
        var clone = f.Attr(f.Attr(aten, "clone"), "default");
        var x = f.Invoke(graph, "placeholder", f.String("x"));
        nint[] settings = [f.Integer(1), f.Integer(1), f.Integer(4), f.Integer(2)];
        nint Node(nint target, params nint[] operands) => f.Invoke(graph, "call_function", target, f.Tuple(operands));
        var view = Node(slice, [x, .. settings]);
        var restored = Node(inverse, [view, x, .. settings]);
        f.Invoke(graph, "output", f.Tuple([Node(clone, restored)]));
        var native = codec.Write(Input());
        var args = f.Tuple([native]);
        var plan = session.ResolvePlan(f, args, session.BindPlan(f, module, args));
        var actual = executor.Execute(plan.Region, [Input()], default).Single();

        var narrow = f.Call(slice, [native, .. settings]);
        var baseView = f.Call(inverse, [narrow, native, .. settings]);
        var reference = f.Call(clone, baseView);
        if (Frame.Int64(f.Invoke(baseView, "is_set_to", native)) == 0 ||
            Frame.Int64(f.Invoke(reference, "is_set_to", native)) != 0)
            throw new InvalidDataException("Unexpected reverse slice alias relationship.");
        int budget = 1024;
        Verify(actual, codec.Read(reference, ref budget));
        Verify(codec.Read(native, ref budget), Input());
        Console.Error.WriteLine("PASS reverse stepped slice over the original storage and isolated clone vs PyTorch.");
    }

    private static void Verify(FxTensor x, FxTensor expected)
    {
        if (x.Type != expected.Type || !x.Shape.SequenceEqual(expected.Shape) || !x.Data.SequenceEqual(expected.Data))
            throw new InvalidDataException("Incorrect reverse slice values.");
    }
}
