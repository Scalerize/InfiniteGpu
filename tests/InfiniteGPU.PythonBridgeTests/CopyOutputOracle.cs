using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Copies and assembly of independently allocated tensors. Test a genuine
/// private destination and ensure the connector does not silently keep its prior value.</summary>
internal static partial class CopyOutputOracle
{
    internal const int FilterCount = 6;
    internal const int PoolCount = 2;
    internal const int Count = 179 + FilterCount + PoolCount;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var fixture = Sample(schema);
        VerifyBinding(schema, fixture.Region, fixture.Inputs);
        var result = new FxRegionExecutor(runtime, default, 4096).Execute(fixture.Region, fixture.Inputs, default).Single();
        Verify(result, fixture.Expected);
    }

    internal static void RejectUnsafe()
    {
        var fixture = Sample(AtenOperations.Resolve("t_copy", "out")!);
        var region = fixture.Region;
        var write = Call(fixture.Write);
        var view = fixture.Allocation with { Name = "view" };
        Reject(region, fixture.Inputs, true);
        Reject(region with { Steps = [Call(view), write, Clone(2)] }, fixture.Inputs);
        Reject(region with { Steps = [Clone(0), write, Clone(2)] }, fixture.Inputs);
        Reject(region with { Outputs = [1, 3] }, fixture.Inputs);
        Reject(region with { Outputs = [2, 3] }, fixture.Inputs);
        Reject(region with { Steps = [Call(fixture.Allocation), write, new(FxOp.Abs, 2)] }, fixture.Inputs);
        Reject(region with { Steps = [Call(fixture.Allocation), write, Clone(2), Clone(1)], Outputs = [3, 4] }, fixture.Inputs);
        Reject(new(0, 2, [write, Clone(2)], [3]), [fixture.Inputs[0], fixture.Expected]);
        Reject(new(0, 2, [Call(fixture.Allocation with { Slots = [1] }), Call(fixture.Write with { Slots = [0, 2] }), Clone(3)],
            [4]), [fixture.Inputs[0], fixture.Inputs[0]]);
        foreach (var name in new[] { "full_like", "ones_like", "zeros_like", "_to_copy" })
        {
            var sample = Sample(AtenOperations.Resolve(name, "out")!);
            var wrongType = Call(new("isposinf", "", [0], new()));
            Reject(sample.Region with { Steps = [wrongType, Call(sample.Write), Clone(2)] }, sample.Inputs);
            Reject(sample.Region, sample.Inputs, true);
        }
        foreach (var name in new[] { "tensordot", "cross", "linalg_cross", "kron", "chain_matmul",
            "linalg_multi_dot", "_addmm_activation", "_euclidean_dist", "linalg_matrix_norm" })
        {
            var sample = Sample(AtenOperations.Resolve(name, "out")!);
            int destination = sample.Inputs.Length;
            Reject(sample.Region, sample.Inputs, true);
            Reject(sample.Region with { Outputs = [destination, destination + 2] }, sample.Inputs);
            int[] slots = [.. sample.Write.Slots];
            slots[0] = destination;
            Reject(sample.Region with
            {
                Steps = [Call(sample.Allocation), Call(sample.Write with { Slots = slots }), Clone(destination + 1)]
            }, sample.Inputs);
        }
        var indexed = Sample(AtenOperations.Resolve("gather", "out")!);
        Reject(indexed.Region with
        {
            Steps = [Call(new("gather", "", [0, 1], indexed.Write.Arguments)), Call(indexed.Write), Clone(3)]
        }, indexed.Inputs);
        var concat = Sample(AtenOperations.Resolve("cat", "out")!);
        Reject(new(0, 2, [Call(concat.Write with { Slots = [0] }), Clone(2)], [3]), concat.Inputs);

        static void Reject(FxRegion region, FxTensor[] inputs, bool training = false)
        {
            try { _ = FxBinding.ForExecution(region, inputs, 4096, training, default); }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("A visible, aliased or resized output was admitted.");
        }
    }

    internal static void Run(string runtime, string model, bool filters = false, bool pools = false)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var compiler = new FxCompiler(scope, torch);
        int calls = 0, values = 0;
        foreach (var schema in AtenOperations.Signatures.Select(id => AtenOperations.Resolve(id.Name, id.Overload)!)
            .Where(AtenOperations.NeedsDedicatedOutput).OrderBy(s => s.Signature, StringComparer.Ordinal))
        {
            if (schema.Name == AtenOperations.FusedDropout || ArithmeticOracle.Includes(schema) || AtenOperations.IsSample(schema) ||
                TupleWriteOracle.IsAdjoint(schema) || TupleWriteOracle.IsComponent(schema)) continue;
            if (filters && !ResizeGradientOracle.Filtered(schema)) continue;
            if (pools && schema.Name is not ("adaptive_avg_pool3d_backward" or "max_pool2d_backward")) continue;
            using var f = new Frame();
            Console.Error.WriteLine($"Checking {schema.Name}.{schema.Overload}.");
            var sample = Sample(schema);
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var nodes = sample.Inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToList();
            var tensors = sample.Inputs.Select(codec.Write).ToList();
            nodes.Add(Invoke(sample.Allocation, nodes, true));
            tensors.Add(Invoke(sample.Allocation, tensors, false));
            var result = Invoke(sample.Write, nodes, true);
            var native = Invoke(sample.Write, tensors, false);
            var clone = f.Attr(f.Attr(aten, "clone"), "default");
            f.Invoke(graph, "output", f.Invoke(graph, "call_function", clone, f.Tuple([result])));
            var plan = compiler.Read(f, calls, module);
            if (!plan.TensorArguments.SequenceEqual(Enumerable.Range(0, sample.Inputs.Length)))
                throw new InvalidDataException("An FX copy changed its operands.");
            VerifyBinding(schema, plan.Region, sample.Inputs);
            int budget = 1024;
            Verify(codec.Read(native, ref budget), sample.Expected);
            Verify(codec.Read(tensors[^1], ref budget), sample.Expected);
            Verify(executor.Execute(plan.Region, sample.Inputs, default).Single(), sample.Expected);
            calls++;
            values += sample.Expected.Shape.Aggregate(1, (size, d) => checked(size * d));

            nint Invoke(FxAtenCall call, List<nint> operands, bool symbolic)
            {
                var signature = call.Resolve();
                var target = f.Attr(f.Attr(aten, signature.Name), signature.Overload.Length == 0 ? "default" : signature.Overload);
                var kwargs = f.Own(Api.PyDict_New());
                var arguments = Array.ConvertAll(call.Slots, index => operands[index]);
                if (!symbolic && signature.Name == "max_pool2d_backward")
                    return PoolGradientOracle.RecomputedReference(f, aten, arguments, call.Arguments);
                int count = arguments.Length - (signature.WritesState ? 1 : 0);
                bool list = signature.Inputs[0].List;
                var first = list ? f.Tuple(arguments.AsSpan(0, count)) : arguments[0];
                if (signature is { Name: "isin", Overload: "Scalar_Tensor_out" } or
                    { Name: "bucketize", Overload: "Scalar_out" })
                {
                    Keyword(signature.Inputs[0].Name, first);
                    var value = call.Arguments.Values.OfType<AtenInteger>().Single(a => a.Name is "element" or "self");
                    first = f.Integer(checked((int)value.Value));
                }
                if (!list)
                    for (int i = 1; i < count; ++i) Keyword(signature.Inputs[i].Name, arguments[i]);
                if (signature.Name == "_embedding_bag_dense_backward")
                    Keyword("per_sample_weights", f.Attr(f.Import("builtins"), "None"));
                foreach (var argument in call.Arguments.Values)
                {
                    if (signature.Name == "isin" && argument.Name == "element") continue;
                    if (signature.Name == "bucketize" && argument.Name == "self") continue;
                    Keyword(argument.Name, argument switch
                    {
                        AtenIntegers axes => f.Tuple(axes.Values.Select(i => f.Integer(checked((int)i))).ToArray()),
                        AtenInteger axis => f.Integer(checked((int)axis.Value)),
                        AtenText mode => f.String(mode.Value),
                        AtenNumber number => f.Invoke(f.Import("builtins"), "float",
                            f.String(number.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture))),
                        AtenNone => f.Attr(f.Import("builtins"), "None"),
                        AtenFlag flag => f.Boolean(flag.Value),
                        _ => throw new InvalidDataException("Unexpected copy attribute.")
                    });
                }
                if (signature.WritesState) Keyword(signature.Inputs[^1].Name, arguments[^1]);
                return symbolic ? f.Invoke(graph, "call_function", target, f.Tuple([first]), kwargs) :
                    f.Own(Api.PyObject_Call(target, f.Tuple([first]), kwargs));

                void Keyword(string name, nint value)
                {
                    if (Api.PyDict_SetItemString(kwargs, name, value) != 0) throw Frame.Failed();
                }
            }
        }
        if (calls != (pools ? PoolCount : filters ? FilterCount : Count))
            throw new InvalidDataException("A copy output was skipped.");
        Console.Error.WriteLine($"PASS {calls} private ATen destinations for copy, assembly, image, vector and mask operations, " +
            $"{values} exact FP32, Bool or Int64 values vs PyTorch and independent fixtures.");
    }

    private static void VerifyBinding(LibrarySchema schema, FxRegion region, FxTensor[] inputs)
    {
        var program = FxBinding.ForExecution(region, inputs, 4096, false, default).Program;
        bool insertionLiteral = schema is { Name: "bucketize" or "searchsorted", Overload: "Scalar_out" };
        bool probabilityLiteral = schema is { Name: "quantile" or "nanquantile", Overload: "scalar_out" } or
            { Name: "median" or "nanmedian", Overload: "out" };
        bool membershipLiteral = schema.Name == "isin" && schema.Overload != "Tensor_Tensor_out";
        int expectedInputs = inputs.Length + (schema.Name is "full_like" or "ones_like" or "zeros_like" ||
            membershipLiteral || insertionLiteral || probabilityLiteral ? 1 : 0);
        IEnumerable<int> operands = Enumerable.Range(0, expectedInputs);
        if (membershipLiteral && schema.Overload == "Scalar_Tensor_out") operands = operands.Reverse();
        if (schema.Name == "bucketize" && !insertionLiteral) operands = operands.Reverse();
        if (schema.Name == "_addmm_activation") operands = [1, 2, 0];
        if (program.Steps.Length != 2 || program.Steps[0].SourceIndex != 1 ||
            !ReferenceEquals(schema, program.Steps[0].Contract?.Schema) ||
            program.InputCount != expectedInputs ||
            !program.Steps[0].Inputs.SequenceEqual(operands))
            throw new InvalidDataException("A copy lost its arguments or source identity.");
    }

    private static void Verify(FxTensor output, FxTensor expected)
    {
        if (output.Type != expected.Type || !output.Shape.SequenceEqual(expected.Shape) ||
            !output.Data.SequenceEqual(expected.Data))
            throw new InvalidDataException("Incorrect contents or shape for an output copy.");
    }
}
