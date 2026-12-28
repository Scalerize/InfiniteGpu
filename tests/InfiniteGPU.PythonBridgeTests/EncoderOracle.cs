using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class EncoderOracle
{
    internal const int Count = 16;
    internal const string Name = "_transformer_encoder_layer_fwd";
    internal const int PrivateOutputs = 1;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        foreach (bool pre in new[] { false, true })
        foreach (bool gelu in new[] { false, true })
        {
            // A constant attention residual shifts rows with unit standard
            // deviation including epsilon. The FFN adds a second constant.
            FxTensor[] inputs = [Data([1, 2, 2], -.5f, .5f, .5f, -.5f), Data([6, 2], new float[12]),
                Data([6], new float[6]), Data([2, 2], 1, 0, 0, 1), Data([2], .5f, .5f),
                Data([2], 1, 1), Data([2], 0, 0), Data([2], 1, 1), Data([2], 0, 0),
                Data([3, 2], 1, 1, -1, -1, 2, 2), Data([3], 0, 0, 0), Data([2, 3], 1, 2, 3, 3, 2, 1),
                Data([2], .25f, .25f)];
            var args = new AtenArguments(new AtenInteger("embed_dim", 2), new AtenInteger("num_heads", 2),
                new AtenFlag("use_gelu", gelu), new AtenFlag("norm_first", pre), new AtenNumber("eps", .75));
            float[] expected = pre ? [.25f, 1.25f, 1.25f, .25f] : [-.5f, .5f, .5f, -.5f];
            TensorOracle.Exercise(runtime, schema, [new(inputs, args, expected)]);
        }
    }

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
        var clone = scope.Attr(scope.Attr(aten, "clone"), "default");
        int calls = 0, values = 0;
        float maximum = 0;
        foreach (bool write in new[] { false, true })
        foreach (bool gelu in new[] { false, true })
        foreach (bool pre in new[] { false, true })
        foreach (int heads in new[] { 1, 2 })
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            int width = heads == 1 ? 3 : 8, hidden = width + 5;
            FxTensor[] inputs = [Values([2, 5, width], 1), Values([3 * width, width], 3),
                Values([3 * width], 7), Values([width, width], 9), Values([width], 11),
                Values([width], 13), Values([width], 2), Values([width], 4), Values([width], 6),
                Values([hidden, width], 15), Values([hidden], 8), Values([width, hidden], 5), Values([width], 12)];
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var nodes = inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            var target = f.Attr(f.Attr(aten, Name), write ? "out" : "default");
            var eps = f.Invoke(f.Import("builtins"), "float", f.String("0.001"));
            var none = f.Attr(f.Import("builtins"), "None");

            nint Invoke(nint[] a, bool symbolic)
            {
                var kwargs = f.Own(Api.PyDict_New());
                if (write)
                {
                    var copy = symbolic ? f.Invoke(graph, "call_function", clone, f.Tuple([a[0]])) : f.Call(clone, a[0]);
                    if (Api.PyDict_SetItemString(kwargs, "out", copy) != 0) throw Frame.Failed();
                }
                nint[] args = [a[0], f.Integer(width), f.Integer(heads), a[1], a[2], a[3], a[4],
                    f.Boolean(gelu), f.Boolean(pre), eps, .. a[5..]];
                nint operands = heads == 1 ? f.Tuple(args) : f.Tuple([.. args, none, none]);
                if (!symbolic) return f.Own(Api.PyObject_Call(target, operands, kwargs));
                var call = f.Invoke(graph, "call_function", target, operands, kwargs);
                return write ? f.Invoke(graph, "call_function", clone, f.Tuple([call])) : call;
            }

            f.Invoke(graph, "output", Invoke(nodes, true));
            var plan = compiler.Read(f, calls, module);
            var binding = FxBinding.ForExecution(plan.Region, inputs, 1 << 20, false, default);
            var step = binding.Program.Steps.Single(s => s.Operation is TransformerEncoder);
            if (plan.TupleResult || step.Contract?.Schema != AtenOperations.Resolve(Name, write ? "out" : "") ||
                !plan.TensorArguments.SequenceEqual(Enumerable.Range(0, inputs.Length)))
                throw new InvalidDataException("Encoder lost its inputs or source schema.");
            var tensors = inputs.Select(codec.Write).ToArray();
            var native = Invoke(tensors, false);
            var actual = executor.Execute(plan.Region, inputs, default).Single();
            int budget = 1 << 20;
            var expected = codec.Read(f.Invoke(native, "contiguous"), ref budget);
            if (expected.Type != actual.Type || !expected.Shape.SequenceEqual(actual.Shape) ||
                !codec.Read(tensors[0], ref budget).Data.SequenceEqual(inputs[0].Data))
                throw new InvalidDataException("Encoder changed its output shape or source data.");
            var reference = MemoryMarshal.Cast<byte, float>(expected.Data);
            var result = MemoryMarshal.Cast<byte, float>(actual.Data);
            for (int i = 0; i < reference.Length; ++i)
            {
                float error = Math.Abs(reference[i] - result[i]);
                if (!(error <= 5e-6f)) throw new InvalidDataException($"Encoder {calls}, element {i}: " +
                    $"expected {reference[i]:R}, received {result[i]:R}.");
                maximum = Math.Max(maximum, error);
            }
            values += result.Length;
            ++calls;
        }
        if (calls != Count) throw new InvalidDataException("Missing encoder case.");
        Console.Error.WriteLine($"PASS {calls} FX/IPC encoder calls, {values} values, maximum error {maximum:R} vs PyTorch.");
    }

    private static FxTensor Values(int[] shape, int seed) => Data(shape,
        [.. Enumerable.Range(0, shape.Aggregate(1, (a, b) => a * b)).Select(i => ((i * seed + 3) % 17 - 8) * .0625f)]);

    private static FxTensor Data(int[] shape, params float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
}
