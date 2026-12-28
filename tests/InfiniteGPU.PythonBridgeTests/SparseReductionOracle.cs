using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class SparseReductionOracle
{
    private const string Forward = "_sparse_mm_reduce_impl";
    private const string Backward = "_sparse_mm_reduce_impl_backward";
    private const string Constructor = "sparse_csr_tensor";
    private const string Overload = "crow_col_value_size";

    private static FxTensor F(int[] dimensions, params float[] values) =>
        new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    private static FxTensor I(int[] dimensions, params long[] values) =>
        new(FxElementType.Int64, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

    private static FxTensor[] Inputs(bool backward, bool maximum)
    {
        var row = I([4], 0, 2, 2, 3);
        var col = I([3], 0, 2, 1);
        var value = F([3], 2, -1, 3);
        var other = F([3, 2], 4, 1, -3, 5, -2, -5);
        var upstream = F([3, 2], 1, 2, 5, 4, 3, -1);
        // The middle row is empty, both selections must be the nnz sentinel.
        var indices = maximum ? I([3, 2], 0, 1, 3, 3, 2, 2) : I([3, 2], 1, 0, 3, 3, 2, 2);
        return backward ? [row, col, value, upstream, other, indices] : [row, col, value, other];
    }

    private static FxTensor Expected(bool backward, bool maximum) =>
        backward ? maximum ? F([3, 2], 2, 0, 9, -3, 0, -2) : F([3, 2], 0, 4, 9, -3, -1, 0)
                 : maximum ? F([3, 2], 8, 5, 0, 0, -9, 15) : F([3, 2], 2, 2, 0, 0, -9, 15);

    private static void Compare(FxTensor output, FxTensor expected)
    {
        if (output.Type != expected.Type || !output.Shape.AsSpan().SequenceEqual(expected.Shape) ||
            !output.Data.AsSpan().SequenceEqual(expected.Data)) throw new InvalidDataException("Incorrect sparse projection.");
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        bool backward = schema.Name == Backward;
        foreach (bool maximum in new[] { true, false })
        {
            var input = Inputs(backward, maximum);
            int first = input.Length;
            var mode = new AtenText("reduce", maximum ? "amax" : "amin");
            var arguments = backward ? new AtenArguments(mode, new AtenIntegers("output_mask", [0, 1])) : new AtenArguments(mode);
            var project = new FxAtenCall(schema.Name, "", backward ? [first, 3, 4, 5] : [first, 3], arguments)
                { Output = backward ? 1 : 0 };
            var pack = new FxAtenCall(Constructor, Overload, [0, 1, 2], new(new AtenIntegers("size", [3, 3])));
            var graph = new FxRegion(0, first, [new(FxOp.Aten, 0, Call: pack), new(FxOp.Aten, first, Call: project)],
                [first + 1]);
            Compare(new FxRegionExecutor(runtime, default, 1 << 20).Execute(graph, input, default).Single(),
                Expected(backward, maximum));
            try
            {
                _ = FxBinding.ForExecution(graph with { Steps = [graph.Steps[0],
                    graph.Steps[1] with { Call = project with { Output = 1 - project.Output } }] }, input, 1 << 20, false, default);
                throw new InvalidOperationException("The private sparse output was observable.");
            }
            catch (NotSupportedException) { }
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
        var build = f.Attr(f.Attr(aten, Constructor), Overload);
        var getItem = f.Attr(f.Import("operator"), "getitem");
        var size = f.Tuple([f.Integer(3), f.Integer(3)]);
        var mask = f.Tuple([f.Boolean(false), f.Boolean(true)]);
        for (int test = 0; test < 2; ++test)
        {
            bool backward = test == 1;
            var name = backward ? Backward : Forward;
            var mode = f.String("amax");
            var input = Inputs(backward, true);
            var operation = f.Attr(f.Attr(aten, name), "default");
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var nodes = input.Select((_, i) => f.Invoke(graph, "placeholder", f.String("x" + i))).ToArray();
            nint Evaluate(nint[] args, bool symbolic)
            {
                nint Invoke(nint op, params nint[] ports) => symbolic
                    ? f.Invoke(graph, "call_function", op, f.Tuple(ports)) : f.Call(op, ports);
                var sparse = Invoke(build, args[0], args[1], args[2], size);
                var pair = backward ? Invoke(operation, sparse, args[3], args[4], mode, args[5], mask)
                    : Invoke(operation, sparse, args[3], mode);
                return Invoke(getItem, pair, f.Integer(test));
            }
            f.Invoke(graph, "output", f.Tuple([Evaluate(nodes, true)]));
            var program = compiler.Read(f, test, module).Region;
            if (program.Steps.Count != 2 || program.Steps[1].Call?.Output != test)
                throw new InvalidDataException("The projection was not explicitly bound.");
            int budget = 1 << 20;
            var reference = codec.Read(Evaluate([.. input.Select(codec.Write)], false), ref budget);
            Compare(reference, Expected(backward, true));
            Compare(executor.Execute(program, input, default).Single(), reference);
            Console.Error.WriteLine($"PASS direct ATen {name} CSR with an empty row and dense projection {test}.");
        }
    }
}

