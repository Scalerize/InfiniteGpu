using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class PolynomialOracle
{
    internal const int Count = 192;
    internal const int OutputSignatures = 36;

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var special = scope.Attr(torch, "special");
        var compiler = new FxCompiler(scope, torch);
        var signatures = AtenOperations.Signatures.Select(id => AtenOperations.Resolve(id.Name, id.Overload)!)
            .Where(s => AtenOperations.Kind(s) == OperationKind.OrthogonalPolynomial)
            .OrderBy(s => s.Signature, StringComparer.Ordinal).ToArray();
        if (signatures.Length != 72 || signatures.Count(s => s.WritesState) != OutputSignatures)
            throw new InvalidDataException("A polynomial overload was skipped.");
        int calls = 0, values = 0;
        double error = 0;
        foreach (var schema in signatures)
        {
            var pure = schema.WritesState ? AtenOperations.FunctionalEquivalent(schema)! : schema;
            if (pure.Overload == "n_scalar")
            {
                foreach (int degree in new[] { 0, 1, 2, 5, 8 }) Compare(schema, degree, false);
                if (!schema.WritesState) Compare(schema, 4, true);
            }
            else
            {
                Compare(schema, null, false);
                if (schema.Overload == "") Compare(schema, null, true);
            }
        }
        if (calls != Count || values != 8640) throw new InvalidDataException("An FX polynomial call was lost.");
        Console.Error.WriteLine($"PASS {signatures.Length} polynomial signatures, {calls} FX/IPC calls, " +
            $"{values} FP32 values vs PyTorch for degrees 0 to 8, maximum absolute error {error:G5}.");

        void Compare(LibrarySchema schema, int? degree, bool functional)
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var y = f.Invoke(graph, "placeholder", f.String("x"));
            string name = schema.Name;
            bool scalarX = schema.Overload.StartsWith("x_scalar", StringComparison.Ordinal);
            float[] xs = name.StartsWith("special_shifted_", StringComparison.Ordinal) ?
                [0, .125f, .5f, .75f, 1] : [-1, -.75f, 0, .5f, 1];
            FxTensor Batch(Func<int, float> value) =>
                Tensor(Enumerable.Range(0, 45).Select(value).ToArray()) with { Shape = [5, 9] };
            var samples = Batch(i => xs[i / 9]);
            var orders = Batch(i => i % 9);
            FxTensor[] tensors = scalarX ? [orders] : degree.HasValue ? [samples] : [samples, orders];
            nint raw = codec.Write(tensors[0]);
            var x = scalarX ? f.Call(f.Attr(f.Import("builtins"), "float"), f.String("0.5")) : y;
            var n = degree.HasValue ? f.Integer(degree.Value) : scalarX ? y :
                f.Invoke(graph, "placeholder", f.String("degree"));
            nint realX = scalarX ? x : raw, realN = degree.HasValue ? n : scalarX ? raw : codec.Write(orders);
            nint target = functional ? f.Attr(special, name[8..]) :
                f.Attr(f.Attr(aten, name), schema.Overload.Length == 0 ? "default" : schema.Overload);
            Console.Error.WriteLine($"Checking {name}.{schema.Overload} degree={degree?.ToString() ?? "tensor"} torch.special={functional}.");
            nint result, native;
            if (schema.WritesState)
            {
                var clone = f.Attr(f.Attr(aten, "clone"), "default");
                var storage = f.Invoke(graph, "call_function", clone, f.Tuple([y]));
                var written = f.Invoke(graph, "call_function", target, f.Tuple([x, n]), Output(storage));
                result = f.Invoke(graph, "call_function", clone, f.Tuple([written]));
                native = f.Own(Api.PyObject_Call(target, f.Tuple([realX, realN]), Output(f.Invoke(raw, "clone"))));
            }
            else
            {
                result = f.Invoke(graph, "call_function", target, f.Tuple([x, n]));
                native = f.Call(target, realX, realN);
            }
            f.Invoke(graph, "output", result);
            var plan = compiler.Read(f, calls, module);
            if (!ReferenceEquals(plan.Region.Steps[schema.WritesState ? 1 : 0].Call?.Resolve(), schema) ||
                !plan.TensorArguments.SequenceEqual(Enumerable.Range(0, tensors.Length)))
                throw new InvalidDataException("Unexpected FX polynomial structure.");
            var actual = executor.Execute(plan.Region, tensors, default).Single();
            int budget = 1024;
            var reference = codec.Read(native, ref budget);
            if (reference.Type != FxElementType.Float32 || actual.Type != reference.Type ||
                reference.Shape is not [5, 9] || !actual.Shape.SequenceEqual(reference.Shape))
                throw new InvalidDataException("Incorrect polynomial tensor layout.");
            var a = MemoryMarshal.Cast<byte, float>(actual.Data);
            var b = MemoryMarshal.Cast<byte, float>(reference.Data);
            for (int i = 0; i < a.Length; i++)
            {
                double delta = Math.Abs((double)a[i] - b[i]);
                if (!(delta <= 1e-5 * Math.Max(1, Math.Abs(b[i]))))
                    throw new InvalidDataException($"Polynomial value {i}: expected {b[i]} got {a[i]}.");
                error = Math.Max(error, delta);
            }
            values += a.Length;
            calls++;

            nint Output(nint temporary)
            {
                var dictionary = f.Own(Api.PyDict_New());
                if (Api.PyDict_SetItemString(dictionary, "out", temporary) != 0) throw Frame.Failed();
                return dictionary;
            }
        }
    }
}
