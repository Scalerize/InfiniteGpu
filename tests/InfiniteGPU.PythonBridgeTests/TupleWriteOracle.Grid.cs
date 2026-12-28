using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal const int GridCases = 5;

    private static Sample Grid(LibrarySchema schema)
    {
        var coordinates = F([5, 2], 0, 0, 0, 3, 2, 4, 2, 0, 2, 1);
        var counts = F([2, 2], 1, 1, 2, 1);
        var first = F([3], 0, 1, 2);
        var second = F([3], 0, 2, 4);
        var uniform = new AtenArguments(new AtenIntegers("bins", [2, 2]));
        return schema.Name == "_histogramdd_bin_edges"
            ? new([coordinates], uniform, [first, second])
            : schema.Overload switch
            {
                "int_bins" => new([coordinates], new(new AtenInteger("bins", 2)), [counts, first, second]),
                "TensorList_bins" => new([coordinates, first, second], new(), [counts, first, second]),
                _ => new([coordinates], uniform, [counts, first, second])
            };
    }

    private static FxRegion GridPlan(LibrarySchema schema, Sample sample)
    {
        int n = sample.Inputs.Length;
        int ports = sample.Expected.Length;
        var steps = new List<FxStep>();
        if (schema.WritesState)
            for (int i = 0; i < ports; ++i)
                steps.Add(new(FxOp.Aten, 0, Call: new(schema.Name, "", [0], sample.Arguments)
                    { Output = i, Parts = ports }));
        int start = n + steps.Count;
        for (int i = 0; i < ports; ++i)
        {
            int[] slots = schema.WritesState ? [0, n + i] : [.. Enumerable.Range(0, n)];
            steps.Add(new(FxOp.Aten, 0, Call: new(schema.Name, schema.Overload, slots, sample.Arguments)
                { Output = i, Parts = ports }));
        }
        for (int i = 0; i < ports; ++i)
            steps.Add(new(FxOp.Aten, start + i, Call: new("clone", "", [start + i], new())));
        return new(0, n, steps, [.. Enumerable.Range(start + ports, ports)]);
    }

    internal static void ExerciseGrid(IRegionExecutor runtime, LibrarySchema schema)
    {
        var sample = Grid(schema);
        var plan = GridPlan(schema, sample);
        Validate(plan, sample, schema);
        var actual = new FxRegionExecutor(runtime, default, Budget(schema)).Execute(plan, sample.Inputs, default);
        if (actual.Count != sample.Expected.Length) throw new InvalidDataException("A grid projection was dropped.");
        for (int i = 0; i < actual.Count; ++i) Check(sample.Expected[i], actual[i]);
        if (schema.WritesState || schema.Overload == "TensorList_bins")
        {
            var escaped = plan with { Outputs = [.. plan.Outputs, sample.Inputs.Length + 1] };
            try { _ = FxBinding.ForExecution(escaped, sample.Inputs, Budget(schema), false, default); }
            catch (NotSupportedException) { return; }
            throw new InvalidDataException("A private edge or a borrowed boundary escaped.");
        }
    }

    internal static void Grids(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var get = scope.Attr(scope.Import("operator"), "getitem");
        var clone = scope.Attr(scope.Attr(aten, "clone"), "default");
        var compiler = new FxCompiler(scope, torch);
        int calls = 0, outputs = 0;
        foreach (var id in AtenOperations.Signatures)
        {
            var schema = AtenOperations.Resolve(id.Name, id.Overload)!;
            if (!AtenOperations.IsHistogramGrid(schema)) continue;
            var sample = Grid(schema);
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var symbolic = sample.Inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            var original = sample.Inputs.Select(codec.Write).ToArray();
            f.Invoke(graph, "output", f.Tuple(Project(symbolic, true)));
            var plan = compiler.Read(f, ++calls, module);
            Validate(plan.Region, sample, schema);
            var native = Project(original, false);
            var actual = executor.Execute(plan.Region, sample.Inputs, default);
            if (!plan.TupleResult || actual.Count != native.Length || native.Length != sample.Expected.Length)
                throw new InvalidDataException("Missing histogram grid projections.");
            int budget = 1 << 20;
            for (int i = 0; i < original.Length; ++i) Check(sample.Inputs[i], codec.Read(original[i], ref budget));
            for (int i = 0; i < native.Length; ++i)
            {
                Check(sample.Expected[i], codec.Read(native[i], ref budget));
                Check(sample.Expected[i], actual[i]);
                outputs++;
            }

            nint[] Project(nint[] values, bool fx)
            {
                var function = f.Attr(f.Attr(aten, schema.Name), "default");
                nint bins = schema.Overload switch
                {
                    "TensorList_bins" => f.Tuple([values[1], values[2]]),
                    "int_bins" => f.Integer(2),
                    _ => f.Tuple([f.Integer(2), f.Integer(2)])
                };
                nint Invoke(nint operation, params nint[] args) =>
                    fx ? f.Invoke(graph, "call_function", operation, f.Tuple(args)) : f.Call(operation, args);
                nint Item(nint source, int index) => Invoke(get, source, f.Integer(index));
                var target = schema.WritesState || schema.Overload == "" ? function :
                    f.Attr(f.Attr(aten, schema.Name), schema.Overload);
                var result = Invoke(target, values[0], bins);
                if (fx && schema.Overload == "int_bins" &&
                    Api.PyDict_SetItemString(f.Attr(result, "meta"), "example_value",
                        f.Tuple([values[0], f.Tuple([values[0], values[0]])])) != 0) throw Frame.Failed();
                var edges = schema.Name == "histogramdd" ? Item(result, 1) : result;
                var first = Item(edges, 0);
                var second = Item(edges, 1);
                if (schema.WritesState)
                {
                    var direct = f.Attr(f.Attr(aten, schema.Name), "out");
                    var options = f.Own(Api.PyDict_New());
                    if (Api.PyDict_SetItemString(options, "out", f.Tuple([first, second])) != 0) throw Frame.Failed();
                    var args = f.Tuple([values[0], bins]);
                    if (fx) f.Invoke(graph, "call_function", direct, args, options);
                    else
                    {
                        f.Invoke(first, "fill_", f.Integer(-1));
                        f.Invoke(second, "fill_", f.Integer(-1));
                        f.Own(Api.PyObject_Call(direct, args, options));
                    }
                }
                return schema.Name == "histogramdd"
                    ? [Invoke(clone, Item(result, 0)), Invoke(clone, first), Invoke(clone, second)]
                    : [Invoke(clone, first), Invoke(clone, second)];
            }
        }
        if (calls != GridCases || outputs != 13) throw new InvalidDataException("Incomplete histogram grid coverage.");
        Console.Error.WriteLine($"PASS {calls} exact histogram grid overloads, {outputs} results via PyTorch and IPC.");
    }
}
