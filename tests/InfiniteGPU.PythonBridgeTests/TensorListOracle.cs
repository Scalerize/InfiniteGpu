using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class TensorListOracle
{
    internal const int Count = 12;

    private static FxTensor[] Sources(string name) => name switch
    {
        "meshgrid" => [Float([3], -2, 7, 5), Float([2], 8, -.5f), Float([], 3), Float([1], 9)],
        "unflatten_dense_tensors" => [Float([8], 51, 52, 53, 54, -5, 6, 9, 10), .. Inputs()],
        _ => Inputs()
    };

    private static FxTensor Float(int[] shape, params float[] items) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(items.AsSpan()).ToArray());

    private static FxTensor[] Inputs() =>
    [
        Float([], -2), Float([3], 8, 0, -.5f), Float([2, 1], 3, 5), Float([2, 1, 1], 9, -11)
    ];

    private static FxTensor[] Expected(string name, bool xy)
    {
        if (name == "_to_cpu") return Inputs();
        if (name == "unflatten_dense_tensors")
            return [Float([], 51), Float([3], 52, 53, 54), Float([2, 1], -5, 6), Float([2, 1, 1], 9, 10)];
        if (name == "meshgrid")
        {
            int[] shape = xy ? [2, 3, 1, 1] : [3, 2, 1, 1];
            return
            [
                Float(shape, xy ? [-2, 7, 5, -2, 7, 5] : [-2, -2, 7, 7, 5, 5]),
                Float(shape, xy ? [8, 8, 8, -.5f, -.5f, -.5f] : [8, -.5f, 8, -.5f, 8, -.5f]),
                Float(shape, 3, 3, 3, 3, 3, 3),
                Float(shape, 9, 9, 9, 9, 9, 9)
            ];
        }
        var result = Inputs();
        if (name == "broadcast_tensors")
        {
            return
            [
                Float([2, 2, 3], [.. Enumerable.Repeat(-2f, 12)]),
                Float([2, 2, 3], 8, 0, -.5f, 8, 0, -.5f, 8, 0, -.5f, 8, 0, -.5f),
                Float([2, 2, 3], 3, 3, 3, 5, 5, 5, 3, 3, 3, 5, 5, 5),
                Float([2, 2, 3], 9, 9, 9, 9, 9, 9, -11, -11, -11, -11, -11, -11)
            ];
        }
        int[][] shapes = name switch
        {
            "atleast_1d" => [[1], [3], [2, 1], [2, 1, 1]],
            "atleast_2d" => [[1, 1], [1, 3], [2, 1], [2, 1, 1]],
            "atleast_3d" => [[1, 1, 1], [1, 3, 1], [2, 1, 1], [2, 1, 1]],
            _ => throw new InvalidDataException("Unexpected list operation.")
        };
        for (int i = 0; i < result.Length; ++i) result[i] = result[i] with { Shape = shapes[i] };
        return result;
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var inputs = Sources(schema.Name);
        bool xy = schema.Overload == "indexing";
        int n = inputs.Length;
        var call = new FxAtenCall(schema.Name, schema.Overload, [.. Enumerable.Range(0, n)],
            xy ? new(new AtenText("indexing", "xy")) : new());
        var source = new FxStep(FxOp.Aten, 0, Call: call);
        var steps = source.PartitionResults(4).ToList();
        for (int i = n; i < n + 4; ++i)
            steps.Add(new(FxOp.Aten, i, Call: new("clone", "", [i], new())));
        var graph = new FxRegion(0, n, steps, [.. Enumerable.Range(n + 4, 4)]);
        var actual = new FxRegionExecutor(runtime, default, 1 << 20).Execute(graph, inputs, default);
        Verify(schema, Expected(schema.Name, xy), actual);
        Reject(graph with { Outputs = [5] }, inputs);
        Reject(graph with { Steps = [source with { Call = call with { Parts = 3 } }, .. steps.Skip(1)] }, inputs);
        Reject(graph with { Steps = [source with { Call = call with { Parts = 4, Output = 4 } }, .. steps.Skip(1)] }, inputs);
        if (schema.Name == "broadcast_tensors")
            Reject(graph, [inputs[0], inputs[1], Float([2], 5, 6), inputs[3]]);
        Reject(graph, [new(FxElementType.Bool, [], [1]), .. inputs.Skip(1)]);

        static void Reject(FxRegion invalid, FxTensor[] values)
        {
            try { _ = FxBinding.ForExecution(invalid, values, 1 << 20, false, default); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("Accepted an invalid tensor-list view.");
        }
    }

    private static void Verify(LibrarySchema schema, FxTensor[] expected, IReadOnlyList<FxTensor> actual)
    {
        if (expected.Length != actual.Count) throw new InvalidDataException("Incorrect tensor-list length.");
        for (int i = 0; i < expected.Length; ++i)
            if (actual[i].Type != FxElementType.Float32 || !actual[i].Shape.AsSpan().SequenceEqual(expected[i].Shape) ||
                !actual[i].Data.AsSpan().SequenceEqual(expected[i].Data))
                throw new InvalidDataException($"Tensor-list mismatch for {schema.Signature}, position {i}.");
    }

    internal static void Run(string runtime, string model, bool unflatten = false, bool toCpu = false)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        nint torch = scope.Import("torch"), aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        nint builtins = scope.Import("builtins"), length = scope.Attr(builtins, "len"), list = scope.Attr(builtins, "list");
        nint operators = scope.Import("operator"), getItem = scope.Attr(operators, "getitem");
        nint multiply = scope.Attr(operators, "mul"), clone = scope.Attr(scope.Attr(aten, "clone"), "default");
        var compiler = new FxCompiler(scope, torch);
        int calls = 0, values = 0;
        foreach (var schema in AtenOperations.Signatures.Select(id => AtenOperations.Resolve(id.Name, id.Overload)!)
            .Where(AtenOperations.IsListView).Where(s => (s.Name == "unflatten_dense_tensors") == unflatten &&
                (s.Name == "_to_cpu") == toCpu)
            .OrderBy(s => s.Signature, StringComparer.Ordinal))
        {
            Check(schema, false);
            if (!unflatten && !toCpu) Check(schema, true);
        }
        if (calls != (unflatten || toCpu ? 1 : Count)) throw new InvalidDataException("Tensor-list oracle omitted a signature.");
        Console.Error.WriteLine($"PASS {calls} FX tensor lists, {values} exact values vs PyTorch including static len/getitem.");

        void Check(LibrarySchema schema, bool wrapper)
        {
            using var f = new Frame();
            Console.Error.WriteLine($"Checking {schema.Name}.{schema.Overload} (wrapper={wrapper}).");
            var input = Sources(schema.Name);
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var symbols = input.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            var tensors = input.Select(codec.Write).ToArray();
            nint op = wrapper ? f.Attr(torch, schema.Name) :
                f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
            nint Args(nint[] parts) => unflatten ? f.Tuple([parts[0], f.Call(list, f.Tuple(parts.AsSpan(1)))]) :
                wrapper ? f.Tuple(parts) : f.Tuple([f.Call(list, f.Tuple(parts))]);
            bool xy = schema.Overload == "indexing";
            var kwargs = f.Own(Api.PyDict_New());
            if (xy && Api.PyDict_SetItemString(kwargs, "indexing", f.String("xy")) != 0) throw Frame.Failed();
            nint expected = f.Own(Api.PyObject_Call(op, Args(tensors), kwargs));
            nint sequence = f.Invoke(graph, "call_function", op, Args(symbols), kwargs);
            int budget = 8192;
            var reference = f.Items(expected, 4).Select(t => codec.Read(f.Invoke(t, "contiguous"), ref budget)).ToArray();
            Verify(schema, Expected(schema.Name, xy), reference);
            // Read a projected list and a literal list. Neither is annotated with example tensors.
            nint Call(nint fn, params nint[] args) => f.Invoke(graph, "call_function", fn, f.Tuple(args));
            var outputs = Enumerable.Range(0, 4)
                .Select(i => Call(clone, Call(getItem, sequence, f.Integer(i == 3 ? -1 : i)))).ToList();
            nint packed = f.Call(list, f.Tuple(symbols)), actualList = f.Call(list, f.Tuple(tensors));
            outputs.Add(Call(multiply, Call(getItem, packed, f.Integer(-2)), Call(length, sequence)));
            outputs.Add(Call(multiply, Call(getItem, sequence, f.Integer(-4)), Call(length, packed)));
            reference = [.. reference,
                codec.Read(f.Call(multiply, f.Item(actualList, input.Length - 2), f.Call(length, expected)), ref budget),
                codec.Read(f.Call(multiply, f.Item(expected, 0), f.Call(length, actualList)), ref budget)];
            f.Invoke(graph, "output", f.Tuple([.. outputs]));
            var compiled = compiler.Read(f, calls, module);
            if (!compiled.TensorArguments.SequenceEqual(Enumerable.Range(0, input.Length)) ||
                compiled.Region.Steps.Count(s => s.Call?.Name == schema.Name && s.Call.Overload == schema.Overload) != 4)
                throw new InvalidDataException("Lost a tensor-list signature or projection.");
            Verify(schema, reference, executor.Execute(compiled.Region, input, default));
            values += reference.Sum(t => t.Data.Length / sizeof(float));
            calls++;
        }
    }
}
