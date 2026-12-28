using InfiniteGPU.Compute.Operators;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class CollectionOracle
{
    internal static int Compare(nint torch, nint aten, ScalarDispatcher dispatch, List<string> failures)
    {
        int count = 0;
        foreach (var schema in Schemas())
        {
            string stage = "target";
            try
            {
                using var f = new Frame();
                nint function = f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
                var sample = Sample(schema);
                TensorIdentities? identities = null;
                if (InfiniteGPU.Formats.PyTorch.AtenOperations.IsTensorMap(schema))
                {
                    identities = new TensorIdentities();
                    // Equal numbers, different objects. Dict(Tensor, t) uses identity for its keys.
                    identities.Remember(f.Invoke(torch, "tensor", f.Integer(5)), 0);
                    identities.Remember(f.Invoke(torch, "tensor", f.Integer(5)), 1);
                }
                bool compare = InfiniteGPU.Formats.PyTorch.AtenOperations.IsTensorComparison(schema);
                if (compare)
                {
                    identities = new TensorIdentities();
                    for (int i = 0; i < 3; ++i)
                    {
                        int number = i == 1 ? 3 : 1;
                        identities.Remember(f.Invoke(torch, "tensor", f.Integer(number)), i, new ScalarValue((long)number));
                    }
                }
                nint Write(CollectionValue value) => dispatch.WriteCollection(f, value, identities);
                CollectionValue Read(nint value, bool entries) => dispatch.ReadCollection(f, value, entries, identities, compare);
                var args = sample.Args.Select(Write).ToArray();
                var parameters = f.Tuple(args);
                nint kwargs = f.Own(Api.PyDict_New());
                // sort.any takes the list of pairs followed by its reverse flag.
                bool pairs = sample.Args is [{ Kind: CollectionKind.Entries }, ..];
                stage = "dispatch";
                if (schema.WritesState)
                {
                    bool rejected = false;
                    try { dispatch.TryCall(f, function, parameters, kwargs, out _); }
                    catch (NotSupportedException) { rejected = true; }
                    if (!rejected || !Equal(sample.Args[0], Read(args[0], pairs)))
                        throw new InvalidDataException("A caller-owned collection was writable.");
                }
                var privateValues = new HashSet<nint>();
                if (args.Length != 0) privateValues.Add(args[0]);
                if (!dispatch.TryCall(f, function, parameters, kwargs, out nint result, privateValues, identities: identities))
                    throw new InvalidDataException("Missing collection binding.");
                var actual = Read(result, sample.Value.Kind == CollectionKind.Entries);
                if (!Equal(actual, sample.Value)) throw new InvalidDataException("Unexpected collection result.");

                stage = "reference";
                nint expected;
                nint state = 0;
                var original = sample.Args.Select(Write).ToArray();
                if (schema.WritesState)
                    (expected, state) = AttributeReference.Run(f, torch, schema, original, Write(sample.Value));
                else
                {
                    try { expected = f.Call(function, original); }
                    catch (InvalidOperationException)
                    {
                        stage = "typed";
                        expected = AttributeReference.Run(f, torch, schema, original, Write(sample.Value)).Value;
                    }
                }
                stage = "result";
                if (!Equal(actual, Read(expected, sample.Value.Kind == CollectionKind.Entries)))
                    throw new InvalidDataException("Different collection result on PyTorch.");
                if (state != 0)
                {
                    stage = "mutation";
                    var written = Read(args[0], pairs);
                    if (!Equal(written, Read(state, pairs)) || !Equal(written, sample.State!.Value))
                        throw new InvalidDataException("Different private collection mutation.");
                }
                count++;
            }
            catch (Exception error) when (SignatureEvidence.MayContinue(error))
            {
                failures.Add($"{schema.Name}.{schema.Overload} {stage} ({error.GetType().Name})");
            }
        }
        if (failures.Count == 0) RebindTensorKeys(torch, aten);
        return count;
    }

    private static void RebindTensorKeys(nint torch, nint aten)
    {
        using var f = new Frame();
        var compiler = new FxCompiler(f, torch);
        var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        var x = f.Invoke(graph, "placeholder", f.String("x"));
        var y = f.Invoke(graph, "placeholder", f.String("y"));
        var data = f.Invoke(graph, "placeholder", f.String("data"));
        var pairs = f.Tuple([f.Tuple([x, f.Integer(7)]), f.Tuple([y, f.Integer(9)])]);
        var map = f.Invoke(graph, "call_function", f.Attr(f.Attr(aten, "dict"), "Tensor"), f.Tuple([pairs]));
        var key = f.Invoke(graph, "call_function", f.Attr(f.Attr(aten, "__getitem__"), "Dict_Tensor"),
            f.Tuple([map, x]));
        var product = f.Invoke(graph, "call_function", f.Attr(torch, "mul"), f.Tuple([data, key]));
        f.Invoke(graph, "output", product);
        var module = f.Invoke(f.Import("types"), "SimpleNamespace");
        Frame.Set(module, "graph", graph);
        if (compiler.TryRead(f, 0, module, default) != null) throw new InvalidDataException("Tensor keys need live aliases.");
        var first = f.Invoke(torch, "tensor", f.Integer(1));
        var second = f.Invoke(first, "clone");
        var tensor = f.Invoke(first, "float");
        string? previous = null;
        for (int i = 0; i < 2; ++i)
        {
            nint args = f.Tuple([first, i == 0 ? second : first, tensor]);
            var live = new FxArguments(f, torch, args, compiler.Scalars, default,
                observations: Runtime.EnvironmentRead.TensorKeys);
            var plan = compiler.TryRead(f, i, module, default, live: live);
            if (previous == live.Signature || plan is not { TensorArguments: [2],
                    Region.Steps: [{ Scalar: float coefficient }] } || coefficient != (i == 0 ? 7 : 9))
                throw new InvalidDataException("Tensor keys used equality by value or transferred key contents.");
            previous = live.Signature;
        }
    }
}
