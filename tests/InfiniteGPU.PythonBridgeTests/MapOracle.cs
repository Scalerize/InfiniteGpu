using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Exercise the actual torch.fx reader and the native operation with the same arguments.
/// Only the derived tensor steps and their buffers cross the AppContainer boundary.</summary>
internal static class MapOracle
{
    internal const int PureCount = 74;
    internal const int WriteCount = 144;
    internal const int Extensions = 11;
    internal const int Count = PureCount + WriteCount + 1;

    internal static void Run(string runtime, string model, bool extensionsOnly = false)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var compiler = new FxCompiler(scope, torch);
        var plans = new FxPlanStore();
        var getItem = scope.Attr(scope.Import("operator"), "getitem");
        var builtins = scope.Import("builtins");
        int calls = 0, elements = 0, inPlace = 0, outWrites = 0;
        double error = 0;
        foreach (var id in AtenOperations.Signatures.OrderBy(i => i.Name, StringComparer.Ordinal)
            .ThenBy(i => i.Overload, StringComparer.Ordinal))
        {
            var schema = AtenOperations.Resolve(id.Name, id.Overload)!;
            if (!AtenOperations.IsMap(schema)) continue;
            if (extensionsOnly && !(AtenOperations.HasScaleVector(schema) ||
                schema.Name is "_foreach_lgamma" or "_foreach_lgamma_" ||
                schema is { Name: "_foreach_maximum_" or "_foreach_minimum_", Overload: "List" })) continue;
            try { Compare(schema); }
            catch (Exception ex) { throw new InvalidDataException($"Mismatch for {schema.Signature}.", ex); }
            if (schema.Inputs[^1].Out) ++outWrites;
            else if (schema.WritesState) ++inPlace;
        }
        if (extensionsOnly)
        {
            if (calls != Extensions || inPlace != 5 || outWrites != 3)
                throw new InvalidDataException("Incomplete list extension coverage.");
            Console.Error.WriteLine(FormattableString.Invariant(
                $"PASS {calls} ATen tensor-list signatures, {inPlace} private in-place and {outWrites} private output calls, {elements} values against native PyTorch, maximum absolute error {error:G5}."));
            return;
        }
        // The high-level overload resolver must distinguish a list of scalars
        // from a list of tensors even when chaining map outputs directly.
        Compare(AtenOperations.Resolve("_foreach_add", "ScalarList")!, chain: true);
        Reject("List", "alpha", 2, 0);
        Reject("List", "unknown", 1, 0);
        Reject("List", "other", 1, 0);
        Reject("List", null, 0, 2);
        Reject("List", null, 0, -3);
        Reject("List_out", null, 0, 0);
        if (calls != Count || inPlace + outWrites != WriteCount) throw new InvalidDataException("Incomplete list coverage.");
        Console.Error.WriteLine(FormattableString.Invariant(
            $"PASS {calls - 1} ATen tensor-list signatures ({inPlace} private in-place, {outWrites} private out) and one chained torch map, {calls} FX/IPC calls, {elements} values against native PyTorch, maximum absolute error {error:G5}, 6 malformed FX cases refused."));

        void Reject(string overload, string? keyword, int value, int index)
        {
            using var f = new Frame();
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var function = f.Attr(f.Attr(aten, "_foreach_add"), overload);
            var x = f.Invoke(graph, "placeholder", f.String("x"));
            var y = f.Invoke(graph, "placeholder", f.String("y"));
            var kwargs = f.Own(Api.PyDict_New());
            if (keyword != null && Api.PyDict_SetItemString(kwargs, keyword, f.Integer(value)) != 0) throw Frame.Failed();
            var node = f.Invoke(graph, "call_function", function, f.Tuple([f.Tuple([x, y]), f.Tuple([y, x])]), kwargs);
            var item = f.Invoke(graph, "call_function", getItem, f.Tuple([node, f.Integer(index)]));
            f.Invoke(graph, "output", item);
            try { compiler.Read(f, 0, module); }
            catch (NotSupportedException) when (index == 0) { return; }
            catch (InvalidDataException ex) when (overload == "List" && keyword == null &&
                index is 2 or -3 && ex.Message == "Tensor sequence position out of range.") { return; }
            throw new InvalidDataException("A malformed tensor-list graph reached execution.");
        }

        void Compare(LibrarySchema source, bool chain = false)
        {
            var schema = source.WritesState ? AtenOperations.FunctionalEquivalent(source)! : source;
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var op = chain ? f.Attr(torch, source.Name) :
                f.Attr(f.Attr(aten, source.Name), source.Overload.Length == 0 ? "default" : source.Overload);
            bool signed = schema.Name is "_foreach_trunc" or "_foreach_frac" or "_foreach_sign" or
                "_foreach_abs" or "_foreach_round" or "_foreach_neg";
            var tensors = new List<FxTensor>
            {
                Tensor(chain ? [6] : [2, 3], signed ? [-2.5f, -1.25f, -.75f, 0, .5f, 1.5f] : [.125f, .25f, .375f, .5f, .75f, .875f]),
                Tensor([4], signed ? [1.75f, -2.25f, 2.5f, -3.5f] : [.8f, .2f, .6f, .4f])
            };
            if (AtenOperations.HasSharedScalar(schema))
                tensors.Add(Tensor([], [.375f]));
            else if (schema.Inputs.Length >= 2)
            {
                tensors.Add(Tensor([2, 3], [.2f, 1.25f, .375f, .25f, .5f, .75f]));
                tensors.Add(Tensor([4], [.25f, .5f, 1.5f, .125f]));
            }
            if (schema.Inputs.Length >= 3)
            {
                tensors.Add(Tensor([2, 3], [.75f, -.125f, .25f, .625f, -.5f, 1.25f]));
                tensors.Add(Tensor([4], [-.75f, .25f, .625f, 1.25f]));
            }
            if (AtenOperations.HasScaleVector(schema)) tensors.Add(Tensor([2], [-.125f, 1.75f]));
            var inputs = tensors.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"x{i}"))).ToArray();
            nint List(nint a, nint b) => f.Invoke(builtins, "list", f.Tuple([a, b]));
            nint Number(string value) => f.Invoke(builtins, "float", f.String(value));
            var native = List(codec.Write(tensors[0]), codec.Write(tensors[1]));
            var symbolic = List(inputs[0], inputs[1]);
            if (chain)
            {
                var pre = f.Attr(torch, "_foreach_mul");
                var factor = Number("1.5");
                native = f.Call(pre, native, factor);
                symbolic = f.Invoke(graph, "call_function", pre, f.Tuple([symbolic, factor]));
            }
            nint scalar = schema.Overload == "ScalarList" ? List(Number("0.75"), Number("0.25")) : Number("0.75");
            nint Operand(int index, bool fx) => fx ? List(inputs[index], inputs[index + 1])
                : List(codec.Write(tensors[index]), codec.Write(tensors[index + 1]));
            nint[] Arguments(nint first, bool fx) => schema.Overload switch
            {
                "" when schema.Name == "_foreach_copy" => [first, Operand(2, fx)],
                "" => [first],
                "Tensor" when AtenOperations.HasScaleVector(schema) =>
                    [first, Operand(2, fx), Operand(4, fx), fx ? inputs[6] : codec.Write(tensors[6])],
                "Tensor" => [first, fx ? inputs[2] : codec.Write(tensors[2])],
                "Scalar" when schema.Name == "_foreach_norm" => [first, f.Integer(2), f.Attr(torch, "float32")],
                "Scalar" or "ScalarList" when schema.Inputs.Length == 3 =>
                    [first, Operand(2, fx), Operand(4, fx), scalar],
                "Scalar" or "ScalarList" when schema.Inputs.Length == 2 => [first, Operand(2, fx), scalar],
                "Scalar" or "ScalarList" => [first, scalar],
                "ScalarAndTensor" => [scalar, first],
                "List" when schema.Inputs.Length == 3 => [first, Operand(2, fx), Operand(4, fx)],
                "List" => [first, Operand(2, fx)],
                _ => throw new InvalidDataException("Unexpected tensor-list signature.")
            };
            nint expected;
            if (source.WritesState)
            {
                var clone = f.Attr(torch, "clone");
                nint Copy(nint value) => f.Invoke(graph, "call_function", clone, f.Tuple([value]));
                var allocate = source.Name is "_foreach_max" or "_foreach_norm"
                    ? f.Attr(f.Attr(aten, "nansum"), "default") : clone;
                nint Temporary(nint value) => f.Invoke(graph, "call_function", allocate, f.Tuple([value]));
                expected = List(f.Call(allocate, f.Item(native, 0)), f.Call(allocate, f.Item(native, 1)));
                var destination = List(Temporary(inputs[0]), Temporary(inputs[1]));
                var nativeKwargs = f.Own(Api.PyDict_New());
                var symbolicKwargs = f.Own(Api.PyDict_New());
                if (source.Inputs[^1].Out)
                {
                    if (Api.PyDict_SetItemString(nativeKwargs, "out", expected) != 0 ||
                        Api.PyDict_SetItemString(symbolicKwargs, "out", destination) != 0) throw Frame.Failed();
                }
                else
                {
                    native = expected;
                    symbolic = destination;
                }
                f.Own(Api.PyObject_Call(op, f.Tuple(Arguments(native, false)), nativeKwargs));
                f.Invoke(graph, "call_function", op, f.Tuple(Arguments(symbolic, true)), symbolicKwargs);
                f.Invoke(graph, "output", f.Tuple([Copy(f.Item(destination, 1)), Copy(f.Item(destination, 0))]));
            }
            else
            {
                expected = f.Call(op, Arguments(native, false));
                var node = f.Invoke(graph, "call_function", op, f.Tuple(Arguments(symbolic, true)));
                nint At(int i) => f.Invoke(graph, "call_function", getItem, f.Tuple([node, f.Integer(i)]));
                if (chain)
                {
                    var cat = f.Attr(torch, "cat");
                    expected = f.Tuple([f.Call(cat, expected)]);
                    f.Invoke(graph, "output", f.Invoke(graph, "call_function", cat, f.Tuple([node])));
                }
                else f.Invoke(graph, "output", f.Tuple([At(-1), At(0)]));
            }
            // Advance past the historical 128-plan boundary in one interpreter.
            int planId = plans.NextId;
            plans.Add(compiler.Read(f, planId, module), default);
            var plan = plans[planId];
            calls++;
            if (plan.TupleResult != !chain || plan.Region.Steps.Count != (source.WritesState ? 6 : chain ? 5 : 2) ||
                !plan.TensorArguments.SequenceEqual(Enumerable.Range(0, tensors.Count)))
                throw new InvalidDataException("Unexpected tensor-list FX plan.");
            if (!ReferenceEquals(plan.Region.Steps[chain || source.WritesState ? 2 : 0].Call?.MapSource, source))
                throw new InvalidDataException("The original tensor-list signature was lost during FX expansion.");
            var outputs = executor.Execute(plan.Region, tensors, default);
            if (outputs.Count != (chain ? 1 : 2) || Frame.Count(expected) != outputs.Count)
                throw new InvalidDataException("Incorrect output count.");
            for (int i = 0; i < outputs.Count; i++)
            {
                int remaining = 4096;
                var reference = codec.Read(f.Invoke(f.Item(expected, outputs.Count - 1 - i), "contiguous"), ref remaining);
                var actual = outputs[i];
                if (reference.Type != actual.Type || !reference.Shape.SequenceEqual(actual.Shape) ||
                    reference.Data.Length != actual.Data.Length) throw new InvalidDataException("Incorrect type or shape.");
                var values = MemoryMarshal.Cast<byte, float>(reference.Data);
                var measured = MemoryMarshal.Cast<byte, float>(actual.Data);
                for (int j = 0; j < values.Length; j++)
                {
                    double delta = Math.Abs(measured[j] - values[j]);
                    if (!(delta <= 2e-6 * (1 + Math.Abs(values[j]))))
                        throw new InvalidDataException($"At [{i},{j}] expected {values[j]}, got {measured[j]}.");
                    error = Math.Max(error, delta);
                    elements++;
                }
            }
        }

        static FxTensor Tensor(int[] shape, ReadOnlySpan<float> values) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values).ToArray());
    }
}
