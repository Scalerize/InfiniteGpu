using System.Runtime.InteropServices;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class AttentionOracle
{
    internal const int Count = 10;

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var dispatcher = new AtenDispatcher(scope, torch, aten, scope.Import("builtins"));
        var graph = scope.Invoke(scope.Attr(torch, "fx"), "Graph");
        nint[] symbols = [.. new[] { "q", "k", "v", "mask" }.Select(s =>
            scope.Invoke(graph, "placeholder", scope.String(s)))];
        var slots = symbols.Select((symbol, i) => (symbol, i)).ToDictionary(x => x.symbol, x => x.i);
        int calls = 0, elements = 0;
        float error = 0;
        Compare(2, 2, 3, 5);
        Compare(1, 1, 2, 4, causal: true);
        Compare(1, 1, 4, 2, causal: true);
        Compare(4, 2, 3, 5, causal: true);
        Compare(4, 1, 1, 17);
        Compare(4, 2, 3, 5, [3, 5]);
        Compare(4, 2, 3, 5, [4, 3, 5]);
        Compare(4, 4, 3, 5, [2, 1, 3, 1], additive: true);
        Compare(4, 2, 3, 5, [2, 4, 3, 5], additive: true);
        Compare(2, 2, 3, 5, [3, 5], additive: true);
        if (calls != Count) throw new InvalidDataException("Incomplete attention coverage.");
        Console.Error.WriteLine($"PASS {calls} attention calls, {elements} values, maximum error {error:R} against PyTorch.");

        void Compare(int heads, int shared, int queries, int keys, int[]? mask = null,
            bool additive = false, bool causal = false)
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            const string name = "scaled_dot_product_attention";
            nint function = calls % 2 == 0 ? f.Attr(f.Attr(aten, name), "default") :
                f.Attr(f.Attr(f.Attr(torch, "nn"), "functional"), name);
            List<FxTensor> inputs =
            [
                Values([2, heads, queries, 4], 1),
                Values([2, shared, keys, 4], 2),
                Values([2, shared, keys, 3], 3)
            ];
            if (mask != null)
            {
                int count = mask.Aggregate(1, (x, y) => x * y);
                if (additive)
                {
                    float[] bias = [.. Enumerable.Range(0, count).Select(i =>
                        i / mask[^1] % queries == 1 ? float.NegativeInfinity : i % 3 * -.5f)];
                    inputs.Add(new(FxElementType.Float32, mask, MemoryMarshal.AsBytes(bias.AsSpan()).ToArray()));
                }
                else inputs.Add(new(FxElementType.Bool, mask, [.. Enumerable.Range(0, count).Select(i =>
                    (byte)(i / keys % queries != 1 && i % 3 != 1 ? 1 : 0))]));
            }
            Console.Error.WriteLine($"Comparing attention {calls}, heads={heads}/{shared}, length={queries}/{keys}.");
            nint keywords = f.Own(Api.PyDict_New());
            if (Api.PyDict_SetItemString(keywords, "is_causal", f.Boolean(causal)) != 0 ||
                Api.PyDict_SetItemString(keywords, "enable_gqa", f.Boolean(heads != shared)) != 0)
                throw new InvalidDataException("Attention keyword binding failed.");
            var arguments = f.Tuple([.. inputs.Select(t => codec.Write(t))]);
            var native = f.Own(Api.PyObject_Call(function, arguments, keywords));
            int budget = 1 << 20;
            var expected = codec.Read(f.Invoke(native, "contiguous"), ref budget);
            var step = dispatcher.Read(f, "call_function", function, f.Tuple(symbols.AsSpan(0, inputs.Count)), keywords, slots);
            if (step.Call is not { Name: name, Overload: "" }) throw new InvalidDataException("Wrong attention opcode.");
            var actual = executor.Execute(new(calls++, inputs.Count, [step], [inputs.Count]), [.. inputs], default).Single();
            if (expected.Type != actual.Type || !expected.Shape.AsSpan().SequenceEqual(actual.Shape) ||
                expected.Data.Length != actual.Data.Length)
                throw new InvalidDataException("Attention shape differs from native PyTorch.");
            var reference = MemoryMarshal.Cast<byte, float>(expected.Data);
            var result = MemoryMarshal.Cast<byte, float>(actual.Data);
            for (int i = 0; i < reference.Length; i++)
            {
                error = Math.Max(error, Math.Abs(reference[i] - result[i]));
                if (!(error <= 5e-6f))
                    throw new InvalidDataException($"Attention mismatch at {i}, expected {reference[i]:R}, received {result[i]:R}.");
            }
            elements += result.Length;
        }

        static FxTensor Values(int[] shape, int seed)
        {
            int length = shape.Aggregate(1, (a, b) => a * b);
            float[] data = [.. Enumerable.Range(0, length).Select(i => ((i * seed + 3) % 7 - 3) * .5f)];
            return new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
        }
    }
}
