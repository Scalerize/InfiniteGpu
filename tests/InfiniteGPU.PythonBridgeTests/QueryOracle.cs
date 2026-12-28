using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.TestHost;
using Q = InfiniteGPU.Runtime.ModelQuery;
using T = InfiniteGPU.Compute.Operators.ScalarType;
using V = InfiniteGPU.Runtime.QueryValue;

namespace InfiniteGPU.PythonBridgeTests;

internal static class QueryOracle
{
    private sealed record Example(QueryValue[] Arguments, QueryValue Expected);
    private static readonly ModelEnvironment Context = new(
        EnvironmentRead.CpuCapability | EnvironmentRead.NnPackAvailable | EnvironmentRead.CudnnFlattenWeight |
        EnvironmentRead.VulkanAvailable | EnvironmentRead.CpuAutocast | EnvironmentRead.DeviceAutocast |
        EnvironmentRead.AutocastType | EnvironmentRead.GradEnabled | EnvironmentRead.Tracing |
        EnvironmentRead.FlashAttention | EnvironmentRead.MathAttention,
        EnvironmentRead.GradEnabled | EnvironmentRead.NnPackAvailable | EnvironmentRead.CpuAutocast |
        EnvironmentRead.FlashAttention | EnvironmentRead.MathAttention,
        "AVX512", T.BFloat16, T.Float16);

    private static Example Sample(ModelQuery op) => op switch
    {
        Q.EnumEqual => new([new([0L, 0L]), new([0L, 0L])], V.Boolean(true)),
        Q.EnumNotEqual => new([new([0L, 0L]), new([0L, 1L])], V.Boolean(true)),
        Q.CompletedFuture => new([V.Boolean(true), V.Integer(17)], V.Integer(17)),
        Q.Is => new([V.Boolean(true), V.Boolean(true)], V.Boolean(true)),
        Q.IsNot => new([V.Boolean(false), V.Boolean(true)], V.Boolean(true)),
        Q.Assert => new([V.Boolean(true), new("shape")], default),
        Q.Unwrap => new([V.Integer(7)], V.Integer(7)),
        Q.Hash => new([default], V.Integer(0)),
        Q.Range => new([V.Integer(-3), default, default], default),
        Q.SizeRange => new([V.Integer(5), default, default], default),
        Q.ParseDevice => new([new("cuda:12")], new(ModelDevice.Indexed("cuda", 12))),
        Q.IndexedDevice => new([new("cpu"), V.Integer(0)], new(ModelDevice.Parse("cpu:0"))),
        Q.DeviceEqual => new([new(ModelDevice.Parse("cpu")), new(ModelDevice.Parse("cpu:0"))], V.Boolean(false)),
        Q.DeviceNotEqual => new([new(ModelDevice.Parse("cuda:1")), new(ModelDevice.Parse("cuda:1"))], V.Boolean(false)),
        Q.CanCast => new([new(T.Complex64), new(T.Float32)], V.Boolean(false)),
        Q.Promote => new([new(T.UInt8), new(T.Int8)], new(T.Int16)),
        Q.TensorScalar => new([new(T.Float32, false), V.Integer(8)], new(T.Float32)),
        Q.ScalarPair => new([new(new ScalarValue(.125)), V.Integer(2)], new(T.Float32)),
        Q.ScalarTensor => new([new(new ScalarValue(.125)), new(T.Int64, true)], new(T.Float32)),
        Q.TensorPair => new([new(T.Int32, false), new(T.Int64, true)], new(T.Int32)),
        Q.CpuCapability => new([], new("AVX512")),
        Q.NnPackAvailable or Q.GradEnabled or Q.CpuAutocast or Q.Scripting => new([], V.Boolean(true)),
        Q.CudnnFlattenWeight or Q.VulkanAvailable or Q.DeviceAutocast or Q.Tracing or Q.HasTorchFunction =>
            new([], V.Boolean(false)),
        Q.AutocastType => new([new("cpu")], new(T.BFloat16)),
        Q.AttentionBackend => new(Enumerable.Range(0, 3).Select(_ => new V(new TensorMetadata(
            new(T.Float32, [1, 2, 3, 4]), [24, 12, 4, 1], 0))).Concat(
            [default, new V(new ScalarValue(0d)), V.Boolean(false), default, V.Boolean(false)]).ToArray(), V.Integer(1)),
        Q.CtcListLengths => new([new(T.Float32, false), new(T.Int32, false), new([2L]), new([1L]), V.Integer(0)],
            V.Boolean(false)),
        Q.CtcTensorLengths => new([new(T.Float32, false), new(T.Int32, false), new(T.Int32, false),
            new(T.Int32, false), V.Integer(0)], V.Boolean(false)),
        _ => throw new InvalidDataException("A model query lacks a sample.")
    };

    private static IEnumerable<LibrarySchema> Schemas() => AtenOperations.QuerySignatures
        .OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Overload, StringComparer.Ordinal)
        .Select(x => AtenOperations.Resolve(x.Name, x.Overload) ?? throw new InvalidDataException("Missing model query."));

    internal static void Contracts()
    {
        var proof = new SignatureEvidence();
        foreach (var schema in Schemas())
            proof.Verify(schema, () =>
            {
                var function = AtenOperations.QueryKindOf(schema) ?? throw new InvalidDataException();
                var sample = Sample(function);
                var actual = ModelQueries.Evaluate(function, sample.Arguments, environment: Context);
                if (actual != sample.Expected || AtenOperations.QueryKindOf(schema with { }) != null)
                    throw new InvalidDataException($"Invalid model query {schema.Signature}.");
                proof.Query(schema, sample.Arguments, actual);
            });
        proof.Complete(nameof(QueryOracle));
        Console.WriteLine($"PASS {proof.CasesRun} graph queries.");
    }

    internal static int Compare(nint torch, nint aten, ScalarDispatcher dispatcher, List<string> failures)
    {
        int count = 0;
        foreach (var schema in Schemas())
        {
            string stage = "target";
            try
            {
                using var f = new Frame();
                var op = AtenOperations.QueryKindOf(schema)!.Value;
                if (op is Q.EnumEqual or Q.EnumNotEqual or Q.CompletedFuture)
                {
                    CompareLocal(f, torch, dispatcher, op);
                    count++;
                    continue;
                }
                nint function = f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
                var sample = Sample(op);
                var layouts = new Dictionary<nint, TensorMetadata>();
                nint Argument(QueryValue value)
                {
                    if (value.Kind != QueryKind.Tensor) return dispatcher.WriteQuery(f, value);
                    if (value.Layout != null)
                    {
                        var shape = f.Tuple([.. value.Layout.Specification.Dimensions.Select(n => f.Integer((int)n))]);
                        var operand = f.Invoke(torch, "zeros", shape);
                        layouts.Add(operand, value.Layout);
                        return operand;
                    }
                    bool scalar = value.Operand.Source == TypeSource.RankZero;
                    var item = value.Operand.Type == T.Float32 ? dispatcher.WriteQuery(f, new(new ScalarValue(2.5))) : f.Integer(2);
                    var tensor = f.Invoke(torch, "tensor", scalar ? item : f.Tuple([item, item]));
                    tensor = f.Invoke(tensor, "to", dispatcher.WriteQuery(f, new(value.Operand.Type)));
                    layouts.Add(tensor, new(new(value.Operand.Type, scalar ? [] : [2]), scalar ? [] : [1], 0));
                    return tensor;
                }
                nint[] args = op is Q.CtcListLengths or Q.CtcTensorLengths
                    ? CtcArguments(f, torch, op, layouts)
                    : sample.Arguments.Take(op is Q.Range or Q.SizeRange ? 1 : op == Q.AttentionBackend ? 3 : sample.Arguments.Length)
                        .Select(Argument).ToArray();
                stage = "reference";
                var result = op switch
                {
                    Q.Is or Q.IsNot or Q.Hash or Q.Unwrap =>
                        AttributeReference.Run(f, torch, schema, args, dispatcher.WriteQuery(f, sample.Expected)).Value,
                    // The pinned JIT's promoted_prim_ops.cpp pops the index as a string.
                    // Verify the typed two-argument constructor and the native parser independently.
                    Q.IndexedDevice => Device(f, torch, aten, dispatcher, args),
                    Q.CtcListLengths or Q.CtcTensorLengths => CtcReference(f, torch, aten, function, schema.Overload, args),
                    _ => f.Call(function, args)
                };
                stage = "dispatch";
                if (!dispatcher.TryCall(f, function, f.Tuple(args), f.Own(Api.PyDict_New()), out var actual, layouts: layouts))
                    throw new InvalidDataException("Missing native query binding.");
                stage = "comparison";
                var reference = dispatcher.ReadQuery(f, result);
                var bound = dispatcher.ReadQuery(f, actual);
                var decoded = sample.Expected.Kind == QueryKind.DataType
                    ? new V(TorchTypeIndex.Decode(bound.Scalar.Integer)) : bound;
                if (reference != bound || ModelEnvironment.Dependency(op) == EnvironmentRead.None && decoded != sample.Expected)
                {
                    stage = $"{stage} {reference.Kind} vs {bound.Kind}";
                    throw new InvalidDataException("Query result mismatch.");
                }
                count++;
            }
            catch (Exception error) when (SignatureEvidence.MayContinue(error))
            {
                failures.Add($"{schema.Name}.{schema.Overload} {stage} ({error.GetType().Name})");
            }
        }
        if (failures.Count == 0)
        {
            ValidatePromotions(torch, aten, dispatcher);
            Rebind(torch, aten, dispatcher);
            ObserveGradientFlag(torch, dispatcher);
        }
        return count;
    }

    private static nint[] CtcArguments(Frame f, nint torch, Q op, Dictionary<nint, TensorMetadata> layouts)
    {
        // A genuine [T,N,C] loss with one non-blank target, not a rank-one dtype witness.
        nint probabilities = f.Invoke(f.Invoke(torch, "zeros", f.Tuple([f.Integer(2), f.Integer(1), f.Integer(3)])),
            "log_softmax", f.Integer(2));
        layouts.Add(probabilities, new(new(T.Float32, [2, 1, 3]), [3, 3, 1], 0));
        nint Vector(int item)
        {
            nint value = f.CallNamed(f.Attr(torch, "tensor"), f.Tuple([f.Integer(item)]), ("dtype", f.Attr(torch, "int32")));
            layouts.Add(value, new(new(T.Int32, [1]), [1], 0));
            return value;
        }
        nint Length(int item) => op == Q.CtcListLengths ? f.Tuple([f.Integer(item)]) : Vector(item);
        return [probabilities, Vector(1), Length(2), Length(1), f.Integer(0)];
    }

    private static nint CtcReference(Frame f, nint torch, nint aten, nint function, string overload, nint[] args)
    {
        var result = Api.PyObject_Call(function, f.Tuple(args), 0);
        if (result != 0) return f.Own(result);
        var error = f.Own(Api.PyErr_GetRaisedException());
        var builtins = f.Import("builtins");
        string message = Frame.Text(f.Call(f.Attr(builtins, "str"), error), 65536);
        bool missing = Frame.Int64(f.Call(f.Attr(builtins, "isinstance"), error, f.Attr(builtins, "NotImplementedError"))) == 1 &&
            message.StartsWith("Could not run 'aten::_use_cudnn_ctc_loss", StringComparison.Ordinal) &&
            message.Contains("'CPU' backend", StringComparison.Ordinal);
        if (!missing && !message.Contains("not compiled with cuDNN support", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected cuDNN eligibility failure.", new InvalidOperationException(message));

        // This CPU wheel does not dispatch the private cuDNN predicate.
        // Check the public PyTorch predicate and the native CPU CTC kernel.
        var cudnn = f.Attr(f.Attr(torch, "backends"), "cudnn");
        var eligible = f.Invoke(cudnn, "is_acceptable", args[0]);
        var loss = f.Attr(f.Attr(aten, "_ctc_loss"), overload.Length == 0 ? "default" : overload);
        var pair = f.Call(loss, [.. args, f.Boolean(false)]);
        double value = Api.PyFloat_AsDouble(f.Invoke(f.Item(pair, 0), "item"));
        // Exactly three valid paths have probability 1/9 each.
        if (Frame.Int64(f.Attr(args[0], "is_cuda")) != 0 || !double.IsFinite(value) ||
            Math.Abs(value - Math.Log(3)) > 1e-6) throw new InvalidDataException("Invalid CPU CTC reference.");
        Console.Error.WriteLine($"CTC {overload}: CPU CTC + cudnn.is_acceptable, private CPU predicate unavailable.");
        return eligible;
    }

    private static void CompareLocal(Frame f, nint torch, ScalarDispatcher dispatcher, Q query)
    {
        var empty = f.Own(Api.PyDict_New());
        if (query == Q.CompletedFuture)
        {
            nint future = f.Invoke(f.Attr(torch, "futures"), "Future");
            nint wait = f.Attr(f.Attr(torch, "jit"), "wait");
            try
            {
                dispatcher.TryCall(f, wait, f.Tuple([future]), empty, out _);
                throw new InvalidDataException("A pending future was consumed.");
            }
            catch (NotSupportedException) { }
            f.Invoke(future, "set_result", f.Integer(17));
            Check(wait, future);
            return;
        }
        nint enums = f.Import("enum");
        nint type = f.Invoke(enums, "Enum", f.String("Direction"), f.String("LEFT RIGHT"));
        nint other = f.Invoke(enums, "Enum", f.String("Other"), f.String("LEFT RIGHT"));
        nint compare = f.Attr(f.Import("operator"), query == Q.EnumEqual ? "eq" : "ne");
        nint left = f.Attr(type, "LEFT");
        Check(compare, left, left);
        Check(compare, left, f.Attr(type, "RIGHT"));
        Check(compare, left, f.Attr(other, "LEFT"));

        void Check(nint target, params nint[] args)
        {
            var native = f.Call(target, args);
            if (!dispatcher.TryCall(f, target, f.Tuple(args), empty, out var actual) ||
                dispatcher.ReadQuery(f, actual) != dispatcher.ReadQuery(f, native))
                throw new InvalidDataException("Invalid sender-only value.");
        }
    }

    private static void ObserveGradientFlag(nint torch, ScalarDispatcher dispatcher)
    {
        using var f = new Frame();
        var input = f.Tuple([f.Invoke(torch, "tensor", f.Tuple([f.Integer(2)]))]);
        var before = f.Invoke(torch, "is_grad_enabled");
        try
        {
            var first = new FxArguments(f, torch, input, dispatcher, default, observations: EnvironmentRead.GradEnabled);
            f.Invoke(torch, "set_grad_enabled", f.Boolean(Frame.Int64(before) == 0));
            var second = new FxArguments(f, torch, input, dispatcher, default, observations: EnvironmentRead.GradEnabled);
            if (first.Signature == second.Signature || first.Environment == second.Environment)
                throw new InvalidDataException("A gradient-mode transition reused a cached signature.");
        }
        finally { f.Invoke(torch, "set_grad_enabled", before); }
    }

    private static void Rebind(nint torch, nint aten, ScalarDispatcher dispatcher)
    {
        using var f = new Frame();
        var compiler = new FxCompiler(f, torch);
        var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        var x = f.Invoke(graph, "placeholder", f.String("x"));
        var typeSource = f.Invoke(graph, "placeholder", f.String("type_source"));
        var result = f.Attr(f.Attr(aten, "result_type"), "Scalar");
        var index = f.Invoke(graph, "call_function", result, f.Tuple([typeSource, f.Integer(1)]));
        var product = f.Invoke(graph, "call_function", f.Attr(torch, "mul"), f.Tuple([x, index]));
        f.Invoke(graph, "output", product);
        var module = f.Invoke(f.Import("types"), "SimpleNamespace");
        Frame.Set(module, "graph", graph);
        if (compiler.TryRead(f, 0, module, default) != null)
            throw new InvalidDataException("A type-dependent graph must wait for actual arguments.");
        var data = f.Invoke(torch, "tensor", f.Tuple([dispatcher.WriteQuery(f, new(new ScalarValue(.125)))]));
        foreach (var type in new[] { T.Int32, T.Float32 })
        {
            var witness = f.Invoke(data, "to", dispatcher.WriteQuery(f, new(type)));
            var live = new FxArguments(f, torch, f.Tuple([data, witness]), dispatcher, default);
            var plan = compiler.TryRead(f, 1, module, default, live: live);
            var expected = Frame.Int64(f.Call(result, witness, f.Integer(1)));
            if (plan is not { TensorArguments: [0], Region.Steps: [{ Scalar: float coefficient }] } ||
                coefficient != expected)
                throw new InvalidDataException("A dtype query transferred its witness or reused the first argument type.");
        }
        Console.Error.WriteLine("PASS one FX graph, two dtype specializations, shape-only input omitted.");
    }

    private static nint Device(Frame f, nint torch, nint aten, ScalarDispatcher dispatcher, nint[] args)
    {
        var device = f.Invoke(torch, "device", args);
        var other = f.Call(f.Attr(f.Attr(aten, "device"), "default"), f.String("cpu:0"));
        if (dispatcher.ReadQuery(f, other) != dispatcher.ReadQuery(f, device))
            throw new InvalidDataException("Device index discrepancy.");
        return device;
    }

    private static void ValidatePromotions(nint torch, nint aten, ScalarDispatcher dispatcher)
    {
        T[] native = [T.Bool, T.UInt8, T.Int8, T.Int16, T.Int32, T.Int64, T.Float16, T.BFloat16,
            T.Float32, T.Float64, T.Complex64, T.Complex128];
        foreach (var a in native)
        foreach (var b in native)
        {
            using var f = new Frame();
            var left = dispatcher.WriteQuery(f, new(a));
            var right = dispatcher.WriteQuery(f, new(b));
            var promote = f.Attr(f.Attr(aten, "promote_types"), "default");
            var cast = f.Attr(f.Attr(aten, "can_cast"), "default");
            nint args = f.Tuple([left, right]), kwargs = f.Own(Api.PyDict_New());
            if (!dispatcher.TryCall(f, promote, args, kwargs, out var output) ||
                Frame.Int64(output) != Frame.Int64(f.Call(promote, left, right)) ||
                !dispatcher.TryCall(f, cast, args, kwargs, out var possible) ||
                Frame.Int64(possible) != Frame.Int64(f.Call(cast, left, right)) ||
                dispatcher.ReadQuery(f, f.Invoke(torch, "promote_types", left, right)) !=
                    new V(TorchTypeIndex.Decode(Frame.Int64(output))))
                throw new InvalidDataException($"Numeric promotion mismatch for {a} and {b}.");
        }
        Console.Error.WriteLine("PASS 144 dtype pairs, boxed ATen results, torch.promote_types and can_cast.");
    }
}
