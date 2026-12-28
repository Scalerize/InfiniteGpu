using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class SelfAttentionOracle
{
    internal const int Count = 12;
    internal const string Name = "_native_multi_head_attention";

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        FxAtenCall call = new(Name, "", [0, 0, 0, 1, 2, 3, 4], new(new AtenInteger("embed_dim", 2),
            new AtenInteger("num_head", 2)));
        var steps = new FxStep(FxOp.Aten, 0, Call: call).TupleResults() ??
            throw new InvalidDataException("Self-attention must return a pair.");
        FxRegion region = new(0, 5, steps, [5, 6]);
        FxTensor[] inputs = [Data([1, 2, 2], [1, 2, 3, 4]), Data([6, 2], [0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 1]),
            Data([6], [0, 0, 0, 0, 0, 0]), Data([2, 2], [1, 0, 0, 1]), Data([2], [1, -1])];
        var binding = FxBinding.ForExecution(region, inputs, 4096, false, default);
        if (!binding.Program.SharesSelfAttention(1) ||
            binding.Program.Steps.Any(s => !ReferenceEquals(s.Contract?.Schema, schema)))
            throw new InvalidDataException("A self-attention projection lost its source identity.");
        var actual = new FxRegionExecutor(runtime, default, 4096).Execute(region, inputs, default);
        if (actual.Count != 2 || !actual[0].Data.SequenceEqual(Data([4], [3, 2, 3, 2]).Data) ||
            !actual[1].Data.SequenceEqual(Data([4], [.5f, .5f, .5f, .5f]).Data))
            throw new InvalidDataException("Incorrect projected context or averaged weights.");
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
        int calls = 0, values = 0;
        float maximum = 0;
        foreach (int heads in new[] { 1, 2 })
        foreach (int channels in new[] { 1, 3, 4 })
        foreach (bool average in new[] { true, false })
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            int width = channels * heads, tokens = channels == 1 ? 2 : 5;
            FxTensor[] inputs = [Values([2, tokens, width], 1), Values([3 * width, width], 3),
                Values([3 * width], 7), Values([width, width], 9), Values([width], 11)];
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var nodes = inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            var target = f.Attr(f.Attr(aten, Name), "default");
            var none = f.Attr(f.Import("builtins"), "None");
            nint Args(nint[] a)
            {
                nint[] required = [a[0], a[0], a[0], f.Integer(width), f.Integer(heads), a[1], a[2], a[3], a[4]];
                return average && channels == 1 ? f.Tuple(required) :
                    f.Tuple([.. required, none, f.Boolean(true), f.Boolean(average), none]);
            }
            var node = f.Invoke(graph, "call_function", target, Args(nodes));
            var get = f.Attr(f.Import("operator"), "getitem");
            nint Port(int index) => f.Invoke(graph, "call_function", get, f.Tuple([node, f.Integer(index)]));
            f.Invoke(graph, "output", f.Tuple([Port(0), Port(-1)]));
            var plan = compiler.Read(f, calls, module);
            var binding = FxBinding.ForExecution(plan.Region, inputs, 1 << 20, false, default);
            if (!plan.TupleResult || !binding.Program.SharesSelfAttention(1) ||
                binding.Program.Steps.Any(s => s.Contract?.Schema?.Name != Name))
                throw new InvalidDataException("Self-attention identity lost.");
            var native = f.Own(Api.PyObject_Call(target, Args([.. inputs.Select(codec.Write)]), 0));
            var actual = executor.Execute(plan.Region, inputs, default);
            if (actual.Count != 2 || Frame.Count(native) != 2) throw new InvalidDataException("Missing attention output.");
            int budget = 1 << 20;
            for (int port = 0; port < 2; ++port)
            {
                var expected = codec.Read(f.Invoke(f.Item(native, port), "contiguous"), ref budget);
                if (expected.Type != actual[port].Type || !expected.Shape.SequenceEqual(actual[port].Shape))
                    throw new InvalidDataException("Incorrect self-attention shape.");
                var reference = MemoryMarshal.Cast<byte, float>(expected.Data);
                var result = MemoryMarshal.Cast<byte, float>(actual[port].Data);
                for (int i = 0; i < reference.Length; ++i)
                {
                    float error = Math.Abs(reference[i] - result[i]);
                    if (!(error <= 5e-6f)) throw new InvalidDataException($"Self-attention {calls}, output {port}, element {i}: " +
                        $"expected {reference[i]:R}, received {result[i]:R}.");
                    maximum = Math.Max(maximum, error);
                }
                values += result.Length;
            }
            ++calls;
        }
        if (calls != Count) throw new InvalidDataException("Missing self-attention case.");
        Console.Error.WriteLine($"PASS {calls} FX/IPC projected self-attention pairs, {values} values, maximum error {maximum:R} vs PyTorch.");
    }

    private static FxTensor Values(int[] shape, int seed) => Data(shape,
        [.. Enumerable.Range(0, shape.Aggregate(1, (a, b) => a * b)).Select(i => ((i * seed + 3) % 17 - 8) * .0625f)]);

    private static FxTensor Data(int[] shape, float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
}
