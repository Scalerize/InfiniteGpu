using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class NamedAxisOracle
{
    internal static void Compare(nint torch, nint aten, FxCompiler compiler, List<string> failures)
    {
        int count = 0;
        foreach (var (name, overload) in AtenOperations.DimensionSignatures.OrderBy(x => x.Name, StringComparer.Ordinal)
                     .ThenBy(x => x.Overload, StringComparer.Ordinal))
        {
            try
            {
                var schema = AtenOperations.Resolve(name, overload) ?? throw new InvalidDataException();
                ReadOverload(torch, aten, compiler, schema);
                count++;
            }
            catch (Exception error) when (SignatureEvidence.MayContinue(error))
            {
                failures.Add($"{name}.{overload} name binding ({error.GetType().Name})");
            }
        }

        foreach (string method in new[] { "sum", "mean", "transpose", "rename", "refine_names", "align_as", "align_to",
                     "align_to.ellipsis_idx", "size", "stride" })
        {
            try { CompareGraph(torch, compiler, method); }
            catch (Exception error) when (SignatureEvidence.MayContinue(error))
            {
                failures.Add($"{method} public named tensor ({error.GetType().Name})");
            }
        }
        Console.Error.WriteLine($"Read {count} exact overloads with named axes and compared public FX tensor methods.");
    }

    // The JIT boxed operator interface cannot carry tensor names on every PyTorch version.
    // Bind FX nodes against the actual dispatcher targets, then use public Tensor methods for names.
    private static void ReadOverload(nint torch, nint aten, FxCompiler compiler, LibrarySchema schema)
    {
        using var f = new Frame();
        var target = f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
        var slots = new Dictionary<nint, int>();
        var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        var kwargs = f.Own(Api.PyDict_New());
        var args = f.Tuple([]);
        nint Input()
        {
            var key = f.Invoke(graph, "placeholder", f.String($"p{slots.Count}"));
            slots.Add(key, slots.Count);
            return key;
        }
        void Set(string name, nint value)
        {
            if (Api.PyDict_SetItemString(kwargs, name, value) != 0) throw Frame.Failed();
        }
        foreach (var input in schema.Inputs)
            Set(input.Name, input.List ? f.Tuple([Input(), Input()]) : Input());
        foreach (var arg in Parameters(schema).Values)
            Set(arg.Name, arg switch
            {
                AtenText text => f.String(text.Value),
                AtenInteger integer => f.Integer(checked((int)integer.Value)),
                AtenFlag flag => f.Boolean(flag.Value),
                AtenNumber number => f.Integer(checked((int)number.Value)),
                AtenType => f.Attr(torch, "float32"),
                AtenDimensionList list => f.Tuple([.. list.Labels.Select(x => f.String(x!))]),
                AtenIntegers list => f.Tuple([.. list.Values.Select(x => f.Integer(checked((int)x)))]),
                _ => throw new InvalidDataException()
            });
        if (schema.Name is "size" or "stride")
        {
            if (!ReferenceEquals(compiler.Properties.Identify(f, "call_function", target, args, kwargs),
                    AtenOperations.PositionalSchema(schema))) throw new InvalidDataException();
            return;
        }
        var result = compiler.Dispatcher.Read(f, "call_function", target, args, kwargs, slots);
        if (!ReferenceEquals(FxDimensions.Named(result), schema) || result.Call?.Slots.Length != slots.Count)
            throw new InvalidDataException("A named operator was lost by the exact FX dispatcher.");
    }

    private static void CompareGraph(nint torch, FxCompiler compiler, string operation)
    {
        using var f = new Frame();
        var codec = new Tensors(f, torch);
        var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        var x = f.Invoke(graph, "placeholder", f.String("x"));
        var n = f.String("N");
        var c = f.String("C");
        var t = f.String("T");
        var builtins = f.Import("builtins");
        var none = f.Attr(builtins, "None");
        string method = operation.Split('.')[0];
        var model = f.Invoke(f.Import("types"), "SimpleNamespace");
        Frame.Set(model, "graph", graph);
        nint other = method == "align_as" ? f.Invoke(graph, "placeholder", f.String("other")) : 0;
        nint[] args = operation switch
        {
            "rename" or "refine_names" => [n, c],
            "align_to" => [c, t, n],
            "align_as" => [other],
            "align_to.ellipsis_idx" => [c, t, f.Attr(builtins, "Ellipsis")],
            "transpose" => [n, c],
            _ => [c]
        };
        bool scalar = method is "size" or "stride";
        var node = f.Invoke(graph, "call_method", f.String(method), f.Tuple([x, .. args]));
        var output = scalar
            ? f.Invoke(graph, "call_function", f.Attr(torch, "mul"), f.Tuple([x, node]))
            : f.Invoke(graph, "call_method", f.String("clone"), f.Tuple([node]));
        f.Invoke(graph, "output", output);

        string? signature = null;
        int runs = method is "sum" or "mean" or "size" or "stride" ? 2 : 1;
        for (int i = 0; i < runs; ++i)
        {
            var input = F([2, 3], 3, 1, 2, 6, 4, 5);
            nint source = codec.Write(input);
            var named = method == "refine_names" ? f.Invoke(source, "rename", n, none) :
                f.Invoke(source, "rename", i == 0 ? n : c, i == 0 ? c : n);
            int budget = 32 * 1024;
            Equal(input, codec.Read(named, ref budget));
            nint reference;
            nint[] values;
            if (method == "align_as")
            {
                nint target = f.Invoke(codec.Write(F([3, 1, 2], 0, 0, 0, 0, 0, 0)), "rename", c, t, n);
                reference = f.Invoke(named, method, target);
                values = [named, target];
            }
            else
            {
                reference = f.Invoke(named, method, args);
                values = [named];
            }
            nint parameters = f.Tuple(values);
            if (compiler.TryRead(f, i, model, default, parameters) != null)
                throw new InvalidDataException("A named graph reused unspecialized metadata.");
            var live = new FxArguments(f, torch, parameters, compiler.Scalars, default);
            if (signature == live.Signature) throw new InvalidDataException("Stale name specialization.");
            signature = live.Signature;
            var plan = compiler.TryRead(f, i, model, default, live: live) ?? throw new InvalidDataException();
            if (method == "align_as" && plan.TensorArguments is not [0])
                throw new InvalidDataException("A layout-only input was sent for execution.");
            if (plan.OutputNames is not [{ } names]) throw new InvalidDataException("Missing labels.");
            if (scalar)
            {
                if (plan.Region.Steps is not [{ Scalar: float coefficient }] || coefficient != Frame.Int64(reference))
                    throw new InvalidDataException("Named dimension property did not resolve on the sender.");
                reference = named;
            }
            else if (method is "sum" or "mean")
            {
                var arguments = plan.Region.Steps[0].Call!.Arguments;
                if (arguments.Values.Single(a => a.Name == "dim") is not AtenIntegers { Values: [var axis] } ||
                    axis != 1 - i) throw new InvalidDataException("A second call reused the first axis.");
            }

            var anonymous = f.Invoke(reference, "rename", none);
            var restored = FxDimensions.Restore(f, anonymous, names);
            if (Api.PyObject_IsTrue(f.Invoke(f.Attr(reference, "names"), "__eq__", f.Attr(restored, "names"))) != 1)
                throw new InvalidDataException("Wrong restored names.");
            if (i == 0 && !scalar)
            {
                var expected = method == "rename" ? input : Expected(method).Single();
                Equal(expected, codec.Read(f.Invoke(anonymous, "contiguous"), ref budget));
            }
        }
    }
}
