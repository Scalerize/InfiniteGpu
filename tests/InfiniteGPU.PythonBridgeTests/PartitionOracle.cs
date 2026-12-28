using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class PartitionOracle
{
    internal const int Writes = 5;
    internal const int Count = 27;
    internal const int GradientCalls = 22;
    private static bool Differentiable(LibrarySchema schema) => (schema.Name, schema.Overload) is
        ("split" or "split_copy", "Tensor") or ("split_with_sizes" or "chunk", "") or
        ("unbind" or "unbind_copy", "int") or ("tensor_split", "sections" or "indices") or
        ("hsplit" or "dsplit", "int") or ("vsplit", "array");

    private sealed record Example(FxTensor[] Inputs, AtenArguments Arguments, FxTensor[] Outputs, int Axis,
        bool Remove, int[] Widths)
    {
        internal FxAtenCall Allocation(int port) => Remove
            ? new("select_copy", "int", [0], new(new AtenInteger("dim", Axis), new AtenInteger("index", port)))
            : new("narrow_copy", "", [0], new(new AtenInteger("dim", Axis), new AtenInteger("start", 0),
                new AtenInteger("length", Widths[port])));
    }

    private static Example Sample(LibrarySchema schema, bool scalar)
    {
        int[] dimensions = [4, 6, 6];
        var input = Float(dimensions, [.. Enumerable.Range(-64, 144).Select(i => (float)i)]);
        FxTensor[] operands = [input];
        int axis = schema.Name switch { "vsplit" => 0, "hsplit" => 1, _ => 2 };
        int extent = dimensions[axis];
        bool remove = schema.Name is "unbind" or "unbind_copy";
        int[] widths;
        var args = new List<AtenArgument>();
        if (schema.Name is not ("dsplit" or "vsplit" or "hsplit")) args.Add(new AtenInteger("dim", -1));
        if (remove) widths = [1, 1, 1, 1, 1, 1];
        else if (schema.Name is "chunk" or "unsafe_chunk")
        {
            args.Add(new AtenInteger("chunks", 4));
            widths = [2, 2, 2];
        }
        else if (schema.Overload is "Tensor" or "Tensor_out")
        {
            args.Add(new AtenInteger("split_size", 4));
            widths = [4, 2];
        }
        else if (schema.Overload == "tensor_indices_or_sections")
        {
            var indices = scalar ? Long([], [4]) : Long([2], [1, -1]);
            operands = [input, indices];
            widths = scalar ? [2, 2, 1, 1] : [1, 4, 1];
        }
        else if (schema.Overload is "array" or "indices")
        {
            args.Add(new AtenIntegers("indices", [1, -1]));
            widths = [1, extent - 2, 1];
        }
        else if (schema.Overload is "int" or "sections")
        {
            bool balanced = schema.Name == "tensor_split";
            args.Add(new AtenInteger("sections", balanced ? 4 : 2));
            widths = balanced ? [2, 2, 1, 1] : [extent / 2, extent / 2];
        }
        else
        {
            args.Add(new AtenIntegers(schema.Overload == "sizes" ? "split_size" : "split_sizes", [2, 1, 3]));
            widths = [2, 1, 3];
        }

        // Independent, coordinate-by-coordinate reference. Include non-contiguous
        // source axes and the rank reduction of unbind.
        int inner = dimensions.Skip(axis + 1).Aggregate(1, (n, d) => n * d);
        int start = 0;
        var expected = new List<FxTensor>();
        foreach (int width in widths)
        {
            int[] shape = [.. dimensions];
            shape[axis] = width;
            if (remove) shape = [.. shape.Where((_, i) => i != axis)];
            var values = Enumerable.Range(0, 144).Where(i => i / inner % extent >= start &&
                i / inner % extent < start + width).Select(i => (float)(i - 64)).ToArray();
            expected.Add(Float(shape, values));
            start += width;
        }
        return new(operands, new([.. args]), [.. expected], axis, remove, widths);
    }

    private static FxTensor Float(int[] shape, float[] items) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(items.AsSpan()).ToArray());
    private static FxTensor Long(int[] shape, long[] items) =>
        new(FxElementType.Int64, shape, MemoryMarshal.AsBytes(items.AsSpan()).ToArray());

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var test = Sample(schema, false);
        var steps = new List<FxStep>();
        int n = test.Inputs.Length, parts = test.Outputs.Length;
        var slots = Enumerable.Range(0, n).ToList();
        if (schema.WritesState)
        {
            for (int i = 0; i < parts; ++i)
            {
                slots.Add(n + i);
                steps.Add(new(FxOp.Aten, 0, Call: test.Allocation(i)));
            }
        }
        var split = new FxStep(FxOp.Aten, 0, Call: new(schema.Name, schema.Overload, [.. slots], test.Arguments));
        int begin = n + steps.Count;
        steps.AddRange(split.PartitionResults(parts));
        int first = n + steps.Count;
        for (int i = 0; i < parts; ++i)
            steps.Add(new(FxOp.Aten, begin + i, Call: new("clone", "", [begin + i], new())));
        var region = new FxRegion(0, n, steps, [.. Enumerable.Range(first, parts)]);
        var actual = new FxRegionExecutor(runtime, default, 1 << 20).Execute(region, test.Inputs, default);
        Verify(schema, test.Outputs, actual);

        // A forged FX program must fail during binding, before invoking the executor.
        int offset = begin - n;
        var part = steps[offset].Call!;
        Reject(Replace(part with { Parts = parts + 1 }), test.Inputs);
        Reject(Replace(part with { Output = parts }), test.Inputs);
        if (schema.WritesState)
        {
            Reject(Replace(part with { Slots = [0, 0] }), test.Inputs);
            Reject(Replace(part with { Slots = [0, n + 1] }), test.Inputs);
        }
        else if (AtenOperations.MayAliasInput(schema))
            Reject(region with { Outputs = [begin] }, test.Inputs);
        if (schema.Overload == "tensor_indices_or_sections")
        {
            Reject(region, [test.Inputs[0], Long([1, 2], [1, -1])]);
            Reject(region, [test.Inputs[0], Long([], [0])]);
        }

        FxRegion Replace(FxAtenCall invalid)
        {
            var changed = steps.ToArray();
            changed[offset] = changed[offset] with { Call = invalid };
            return region with { Steps = changed };
        }

        void Reject(FxRegion invalid, FxTensor[] inputs)
        {
            try { _ = FxBinding.ForExecution(invalid, inputs, 1 << 20, false, default); }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException) { return; }
            throw new InvalidDataException($"Invalid partition accepted for {schema.Signature}.");
        }
    }

    private static void Verify(LibrarySchema schema, FxTensor[] expected, IReadOnlyList<FxTensor> actual)
    {
        if (expected.Length != actual.Count) throw new InvalidDataException("A partition result was lost.");
        for (int i = 0; i < actual.Count; ++i)
            if (expected[i].Type != actual[i].Type || !expected[i].Shape.AsSpan().SequenceEqual(actual[i].Shape) ||
                !expected[i].Data.AsSpan().SequenceEqual(actual[i].Data))
                throw new InvalidDataException($"Partition mismatch at {schema.Signature}, output {i}.");
    }

    internal static void Run(string runtime, string model, bool gradients = false)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var clone = scope.Attr(scope.Attr(aten, "clone"), "default");
        var getItem = scope.Attr(scope.Import("operator"), "getitem");
        var compiler = new FxCompiler(scope, torch);
        if (gradients) scope.Invoke(torch, "set_grad_enabled", scope.Boolean(true));
        int calls = 0, values = 0;
        foreach (var schema in AtenOperations.Signatures.Select(id => AtenOperations.Resolve(id.Name, id.Overload)!)
            .Where(AtenOperations.IsPartition).OrderBy(s => s.Signature, StringComparer.Ordinal))
        {
            if (gradients && !Differentiable(schema)) continue;
            Check(schema, false);
            if (schema.Overload == "tensor_indices_or_sections") Check(schema, true);
        }
        if (calls != (gradients ? GradientCalls : Count)) throw new InvalidDataException("A partition overload was missed.");
        Console.Error.WriteLine($"PASS {calls} FX/IPC partitions, {values} exact values vs PyTorch{(gradients ? " including input gradients" : "")}.");

        void Check(LibrarySchema schema, bool scalar)
        {
            Console.Error.WriteLine($"Checking {schema.Name}.{schema.Overload}.");
            using var f = new Frame();
            var sample = Sample(schema, scalar);
            int parts = sample.Outputs.Length;
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var nodes = sample.Inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            var tensors = sample.Inputs.Select(codec.Write).ToArray();
            if (gradients) f.Invoke(tensors[0], "requires_grad_", f.Boolean(true));
            var tensorParts = new nint[parts];
            var nodeParts = new nint[parts];
            if (schema.WritesState)
            {
                for (int port = 0; port < parts; ++port)
                {
                    var allocation = sample.Allocation(port);
                    tensorParts[port] = Invoke(allocation.Resolve(), allocation.Arguments, tensors, false);
                    nodeParts[port] = Invoke(allocation.Resolve(), allocation.Arguments, nodes, true);
                }
            }
            var value = Invoke(schema, sample.Arguments, tensors, false);
            var split = Invoke(schema, sample.Arguments, nodes, true);
            if (!schema.WritesState)
            {
                if (Api.PyDict_SetItemString(f.Attr(split, "meta"), "example_value", value) != 0) throw Frame.Failed();
                tensorParts = f.Items(value, parts).ToArray();
                for (int port = 0; port < parts; ++port)
                    nodeParts[port] = f.Invoke(graph, "call_function", getItem,
                        f.Tuple([split, f.Integer(port == parts - 1 ? -1 : port)]));
            }

            int budget = 8192;
            var reference = tensorParts.Select(t => codec.Read(f.Invoke(t, "contiguous"), ref budget)).ToArray();
            Verify(schema, sample.Outputs, reference);
            var results = nodeParts.Select(n => gradients
                ? f.Invoke(graph, "call_function", f.Attr(f.Import("operator"), "mul"), f.Tuple([n, f.Integer(1)]))
                : f.Invoke(graph, "call_function", clone, f.Tuple([n]))).ToArray();
            f.Invoke(graph, "output", f.Tuple(results));
            var compiled = compiler.Read(f, calls, module);
            if (!compiled.TensorArguments.SequenceEqual(Enumerable.Range(0, sample.Inputs.Length)) ||
                compiled.Region.Steps.Count(s => s.Call?.Name == schema.Name && s.Call.Overload == schema.Overload) != parts)
                throw new InvalidDataException("An FX partition changed its arguments or output count.");
            if (gradients)
            {
                var forward = FxGradients.Forward(compiled.Region);
                FxGradients.CheckBackwardBudget(compiled.Region,
                    FxBinding.ForExecution(forward, sample.Inputs, 1 << 20, true, default));
                var saved = executor.Execute(forward, sample.Inputs, default);
                Verify(schema, reference, saved.Skip(parts).ToArray());
                var seeds = reference.Select((t, i) => Float(t.Shape, Enumerable.Range(1, t.Data.Length / sizeof(float))
                    .Select(j => (i * 200 + j) * .125f).ToArray())).ToArray();
                var oracle = f.Invoke(f.Attr(torch, "autograd"), "grad", f.Tuple(tensorParts),
                    f.Tuple(tensors), f.Tuple(seeds.Select(codec.Write).ToArray()));
                var expected = codec.Read(f.Invoke(f.Item(oracle, 0), "contiguous"), ref budget);
                var reverse = FxGradients.Backward(compiled.Region, [.. sample.Inputs, .. saved], seeds);
                Verify(schema, [expected], executor.Execute(reverse.Region, reverse.Inputs, default));
                ++calls;
                values += expected.Data.Length / sizeof(float);
            }
            else Verify(schema, reference, executor.Execute(compiled.Region, sample.Inputs, default));
            values += reference.Sum(t => t.Data.Length / sizeof(float));
            calls++;

            nint Invoke(LibrarySchema op, AtenArguments arguments, nint[] inputs, bool symbolic)
            {
                var function = f.Attr(f.Attr(aten, op.Name), op.Overload.Length == 0 ? "default" : op.Overload);
                var kwargs = f.Own(Api.PyDict_New());
                foreach (var arg in arguments.Values)
                {
                    nint attr = arg switch
                    {
                        AtenInteger number => f.Integer(checked((int)number.Value)),
                        AtenIntegers list => f.Tuple(Array.ConvertAll(list.Values, v => f.Integer(checked((int)v)))),
                        _ => throw new InvalidDataException("Invalid partition attribute.")
                    };
                    if (Api.PyDict_SetItemString(kwargs, arg.Name, attr) != 0) throw Frame.Failed();
                }
                if (op.WritesState &&
                    Api.PyDict_SetItemString(kwargs, "out", f.Tuple(symbolic ? nodeParts : tensorParts)) != 0)
                    throw Frame.Failed();
                return symbolic ? f.Invoke(graph, "call_function", function, f.Tuple(inputs), kwargs)
                    : f.Own(Api.PyObject_Call(function, f.Tuple(inputs), kwargs));
            }
        }
    }
}
