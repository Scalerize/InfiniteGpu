using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Compare all supported statistical overloads, including explicit destinations,
/// against the pinned ATen runtime. No user model or tensor is used as a probe.</summary>
internal static class StatisticsOracle
{
    internal const int Count = 82;
    internal const int OutputSignatures = 12;

    internal static bool Matches(OperationKind? kind) =>
        kind is OperationKind.ReduceAll or OperationKind.ReduceAny or OperationKind.NaNSum or
            OperationKind.NaNMean or OperationKind.Variance or OperationKind.StandardDeviation;

    private enum Variant { Aten, Torch, Method }

    internal static void Run(string runtime, string model)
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
        double error = 0;
        var signatures = AtenOperations.Signatures.Select(id => AtenOperations.Resolve(id.Name, id.Overload)!)
            .Where(s => (!s.WritesState || s.Outputs.Length == 1) && Matches(AtenOperations.Kind(s)))
            .OrderBy(s => s.Signature, StringComparer.Ordinal).ToArray();
        if (signatures.Length != 34 || signatures.Count(s => s.WritesState) != OutputSignatures ||
            signatures.Count(s => s.Outputs.Length == 2) != 6)
            throw new InvalidDataException("Unexpected statistical overloads.");
        foreach (var signature in signatures)
        {
            Compare(signature, false, Variant.Aten);
            Compare(signature, true, Variant.Aten);
        }
        foreach (string name in new[] { "all", "any", "nanmean", "nansum", "std", "var" })
        {
            var schema = AtenOperations.Resolve(name, name switch
            {
                "all" or "any" => "dim",
                "std" or "var" => "correction",
                _ => ""
            })!;
            Compare(schema, false, Variant.Torch);
            Compare(schema, false, Variant.Method);
        }
        foreach (string name in new[] { "std_mean", "var_mean" })
            Compare(AtenOperations.Resolve(name, "correction")!, false, Variant.Torch);
        if (calls != Count || values != 464) throw new InvalidDataException($"Missing statistical cases: {calls}/{values}.");
        Console.Error.WriteLine($"PASS {signatures.Length} ATen statistical signatures, {calls} FX/IPC calls, " +
            $"{values} Bool or FP32 values vs PyTorch with NaN, infinity and empty tuples, maximum absolute error {error:G5}.");

        void Compare(LibrarySchema schema, bool second, Variant variant)
        {
            using var f = new Frame();
            string name = schema.Name;
            bool logical = name is "all" or "any" or "_is_all_true" or "_is_any_true";
            bool numericMask = name is "all" or "any" && !second;
            var pure = schema.WritesState ? AtenOperations.FunctionalEquivalent(schema)! : schema;
            var codec = new Tensors(f, torch);
            bool moments = schema.Outputs.Length == 2;
            FxTensor input = Sample(logical && !numericMask, moments || name is "std" or "var", second, moments);
            var source = codec.Write(input);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var node = f.Invoke(graph, "placeholder", f.String("x"));
            var args = new List<(string, nint)>();
            if (pure.Attributes.Any(a => a.Name == "dim"))
            {
                nint dim;
                if (logical)
                    dim = pure.Overload == "dim" ? f.Integer(second ? 1 : -1) :
                        second ? f.Tuple([]) : f.Tuple([f.Integer(0), f.Integer(-1)]);
                else
                {
                    bool pair = variant == Variant.Aten && (pure.Overload == "correction" ? !second : second);
                    dim = pair ? f.Tuple([f.Integer(0), f.Integer(-1)]) : f.Tuple([f.Integer(-1)]);
                }
                args.Add(("dim", dim));
                args.Add(("keepdim", f.Boolean(second)));
            }
            if (pure.Attributes.Any(a => a.Name == "unbiased")) args.Add(("unbiased", f.Boolean(!second)));
            if (pure.Attributes.Any(a => a.Name == "correction"))
                args.Add(("correction", second ? f.Call(f.Attr(f.Import("builtins"), "float"), f.String("0.5")) : f.Integer(0)));

            Console.Error.WriteLine($"Checking {variant}.{name}.{schema.Overload}, pass {(second ? 2 : 1)}.");
            nint temp = 0, destination = 0;
            if (schema.WritesState)
            {
                // The original allocation must be private and use only this input. Give it
                // different contents so that returning the old result cannot pass the test.
                string previous = name switch
                {
                    "all" => "any", "any" => "all", "std" => "var", "var" => "std",
                    "nansum" => "nanmean", _ => "nansum"
                };
                var producer = Target(previous, pure.Overload);
                temp = Symbolic(producer, false, 0);
                destination = f.CallNamed(producer, source, args.ToArray());
            }
            var target = variant switch
            {
                Variant.Aten => Target(name, schema.Overload),
                Variant.Torch => f.Attr(torch, name),
                _ => f.String(name)
            };
            var resultNode = Symbolic(target, variant == Variant.Method, temp);
            if (schema.WritesState)
            {
                resultNode = f.Invoke(graph, "call_function", Target("clone", ""), f.Tuple([resultNode]));
                args.Add(("out", destination));
            }
            if (moments)
            {
                var get = f.Attr(f.Import("operator"), "getitem");
                nint Pick(int output) => f.Invoke(graph, "call_function", get, f.Tuple([resultNode, f.Integer(output)]));
                resultNode = f.Tuple([Pick(0), Pick(-1)]);
            }
            f.Invoke(graph, "output", resultNode);
            var plan = compiler.Read(f, calls, module);
            var call = plan.Region.Steps[schema.WritesState ? 1 : 0].Call;
            if (call == null || call.Name != name || plan.TupleResult != moments ||
                moments && plan.Region.Steps[1].Call?.Output != 1 ||
                variant == Variant.Aten && !ReferenceEquals(call.Resolve(), schema) ||
                !plan.TensorArguments.SequenceEqual([0]))
                throw new InvalidDataException("Incorrect FX statistical overload.");
            var native = variant == Variant.Method ? MethodCall() : f.CallNamed(target, source, args.ToArray());
            int budget = 2048;
            var actual = executor.Execute(plan.Region, [input], default);
            if (actual.Count != schema.Outputs.Length) throw new InvalidDataException("Incorrect statistics arity.");
            for (int i = 0; i < actual.Count; i++)
                CompareTensor(codec.Read(moments ? f.Item(native, i) : native, ref budget), actual[i], logical, name, mean: i == 1);
            calls++;

            nint Target(string operation, string overload) =>
                f.Attr(f.Attr(aten, operation), overload.Length == 0 ? "default" : overload);
            nint Keywords(nint output)
            {
                var dict = f.Own(Api.PyDict_New());
                foreach (var (key, value) in args)
                    if (Api.PyDict_SetItemString(dict, key, value) != 0) throw Frame.Failed();
                if (output != 0 && Api.PyDict_SetItemString(dict, "out", output) != 0) throw Frame.Failed();
                return dict;
            }
            nint MethodCall() => f.Own(Api.PyObject_Call(f.Attr(source, name), f.Tuple([]), Keywords(0)));
            nint Symbolic(nint op, bool method, nint output) =>
                f.Invoke(graph, method ? "call_method" : "call_function", op, f.Tuple([node]), Keywords(output));
        }

        void CompareTensor(FxTensor expected, FxTensor actual, bool logical, string name, bool mean)
        {
            if (actual.Type != expected.Type || !actual.Shape.SequenceEqual(expected.Shape) ||
                actual.Data.Length != expected.Data.Length)
                throw new InvalidDataException("Incorrect FX statistics output layout.");
            if (logical)
            {
                if (actual.Type != FxElementType.Bool || !actual.Data.SequenceEqual(expected.Data))
                    throw new InvalidDataException("A logical reduction disagrees with PyTorch.");
                values += actual.Data.Length;
            }
            else
            {
                var reference = MemoryMarshal.Cast<byte, float>(expected.Data);
                var observed = MemoryMarshal.Cast<byte, float>(actual.Data);
                for (int i = 0; i < reference.Length; i++)
                {
                    float a = reference[i], b = observed[i];
                    if (a == b || float.IsNaN(a) && float.IsNaN(b)) continue;
                    double delta = Math.Abs((double)a - b);
                    if (mean || !double.IsFinite(delta) || delta > 1e-6 * Math.Max(1, Math.Abs(a)))
                        throw new InvalidDataException($"Incorrect {name} at {i}: expected {a} got {b}.");
                    error = Math.Max(error, delta);
                }
                values += observed.Length;
            }
        }
    }

    private static FxTensor Sample(bool boolean, bool centered, bool second, bool moments)
    {
        float[] numbers =
        [
            0, -0f, 0, 0, 1, 1, -3, 5, 0, 1, -1, 1, -2, 0, 2, 4,
            5, 1, -1, 4, -1, 0, 1, 7
        ];
        if (moments)
        {
            // A narrow mean over a large offset would lose the low bits before centering.
            numbers[1] = 0;
            if (second)
                for (int i = 0; i < numbers.Length; i++) numbers[i] += 1048576;
        }
        if (boolean) return new(FxElementType.Bool, [2, 3, 4], numbers.Select(v => v == 0 ? (byte)0 : (byte)1).ToArray());
        if (!centered)
        {
            numbers[4] = float.PositiveInfinity;
            numbers[7] = float.NaN;
            numbers[12] = float.NegativeInfinity;
            if (second) Array.Fill(numbers, float.NaN, 16, 4);
            else Array.Fill(numbers, float.NaN, 20, 4);
        }
        return new(FxElementType.Float32, [2, 3, 4], MemoryMarshal.AsBytes(numbers.AsSpan()).ToArray());
    }
}
