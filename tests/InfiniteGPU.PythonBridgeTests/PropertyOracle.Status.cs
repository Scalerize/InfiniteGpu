using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class PropertyOracle
{
    private static bool IsStatus(TensorProperty property) =>
        TensorProperties.Inspection(property).HasFlag(TensorInspection.Local);

    private static void StatusContract(SignatureEvidence log, LibrarySchema schema, TensorProperty operation)
    {
        var detached = new TensorMetadata(new(ScalarType.Float32, [2, 3]), [3, 1], 0);
        try
        {
            detached.Read(operation);
            throw new InvalidDataException("A tensor status was inferred without a live descriptor.");
        }
        catch (NotSupportedException) { }
        var tensor = new TensorMetadata(detached.Specification, [3, 1], 0)
        {
            Status = new(Pinned: true, Leaf: false, Inference: false, ZeroTensor: false, OutputNumber: 3,
                Version: 7, RetainsGradient: true)
        };
        var expected = operation switch
        {
            TensorProperty.DeviceIndex => new ScalarValue(-1L),
            TensorProperty.OutputNumber => new ScalarValue(3L),
            TensorProperty.Version => new ScalarValue(7L),
            TensorProperty.Pinned or TensorProperty.RetainsGradient => new ScalarValue(true),
            TensorProperty.Leaf or TensorProperty.Inference or TensorProperty.ZeroTensor or
                TensorProperty.Distributed or TensorProperty.CudnnAcceptable => new ScalarValue(false),
            _ => throw new InvalidDataException(schema.Signature)
        };
        var value = tensor.Read(operation);
        if (value.Scalar != expected) throw new InvalidDataException(schema.Signature);
        log.Property(schema, [tensor], value);
    }

    internal static void Status(string runtime, string model)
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
        var source = codec.Write(new(FxElementType.Float32, [2, 3], new byte[24]));
        var shape = f.Tuple([f.Integer(2), f.Integer(3)]);
        var zero = f.Invoke(torch, "_efficientzerotensor", shape);
        var none = f.Attr(f.Import("builtins"), "None");
        var empty = f.Own(Api.PyDict_New());
        nint inference, second;
        var context = f.Invoke(torch, "inference_mode");
        f.Invoke(context, "__enter__");
        try { inference = f.Invoke(torch, "ones", shape); }
        finally { f.Invoke(context, "__exit__", none, none, none); }
        f.Invoke(torch, "set_grad_enabled", f.Boolean(true));
        try
        {
            var leaf = f.Invoke(f.Invoke(source, "clone"), "requires_grad_", f.Boolean(true));
            second = f.Item(f.Invoke(leaf, "unbind"), 1);
            f.Invoke(second, "retain_grad");
        }
        finally { f.Invoke(torch, "set_grad_enabled", f.Boolean(false)); }
        int count = 0, checks = 0;
        foreach (var schema in Schemas())
        {
            var operation = AtenOperations.PropertyKind(schema) ?? throw new InvalidDataException();
            if (!IsStatus(operation)) continue;
            count++;
            var op = f.Attr(f.Attr(aten, schema.Name), "default");
            var inspection = TensorProperties.Inspection(operation);
            Check(source);
            switch (operation)
            {
                case TensorProperty.Leaf or TensorProperty.OutputNumber or TensorProperty.RetainsGradient: Check(second); break;
                case TensorProperty.Inference: Check(inference); break;
                case TensorProperty.ZeroTensor: Check(zero); break;
                case TensorProperty.Pinned: Check(source, explicitDefault: true); break;
                case TensorProperty.Version:
                    try
                    {
                        codec.Metadata(inference, inspection);
                        throw new InvalidDataException("An inference tensor exposed a mutation counter.");
                    }
                    catch (NotSupportedException) { }
                    break;
            }

            void Check(nint input, bool explicitDefault = false)
            {
                nint[] args = explicitDefault ? [input, none] : [input];
                nint tuple = f.Tuple(args);
                if (compiler.Properties.Identify(f, "call_function", op, tuple, empty) != schema)
                    throw new InvalidDataException(schema.Signature);
                var layouts = new Dictionary<nint, TensorMetadata> { [input] = codec.Metadata(input, inspection) };
                var actual = compiler.Properties.Evaluate(f, schema, op, tuple, empty, layouts);
                if (compiler.Scalars.Read(f, f.Call(op, args)) != compiler.Scalars.Read(f, actual))
                    throw new InvalidDataException(schema.Signature);
                checks++;
            }
        }
        if (count != 10 || checks != 16) throw new InvalidDataException("Incomplete status comparison.");

        var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        var x = f.Invoke(graph, "placeholder", f.String("x"));
        var subject = f.Invoke(graph, "placeholder", f.String("subject"));
        var counter = f.Invoke(graph, "call_function", f.Attr(f.Attr(aten, "_version"), "default"), f.Tuple([subject]));
        var output = f.Invoke(graph, "call_function", f.Attr(torch, "add"), f.Tuple([x, counter]));
        f.Invoke(graph, "output", output);
        var module = f.Invoke(f.Import("types"), "SimpleNamespace");
        Frame.Set(module, "graph", graph);
        var input = new FxTensor(FxElementType.Float32, [1], BitConverter.GetBytes(2f));
        var argsTuple = f.Tuple([codec.Write(input), source]);
        var key = session.BindPlan(f, module, argsTuple);
        FxPlan? first = null;
        for (int i = 0; i < 3; i++)
        {
            if (i == 2) f.Invoke(source, "add_", f.Integer(1));
            var plan = session.ResolvePlan(f, argsTuple, key);
            first ??= plan;
            var expected = 2f + Frame.Int64(f.Attr(source, "_version"));
            if (ReferenceEquals(plan, first) != (i < 2) || !plan.TensorArguments.AsSpan().SequenceEqual([0]) ||
                BitConverter.ToSingle(executor.Execute(plan.Region, [input], default).Single().Data) != expected)
                throw new InvalidDataException("A stale version-specialized plan escaped its invocation.");
        }
        Console.Error.WriteLine($"PASS {count} local tensor states, {checks} native comparisons, three version-sensitive FX calls.");
    }
}
