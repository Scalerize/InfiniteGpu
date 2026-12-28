using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class PackedAttentionOracle
{
    internal const int Count = 6;
    internal const string Name = "_transform_bias_rescale_qkv";

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        FxAtenCall call = new(Name, "", [0, 1], new(new AtenInteger("num_heads", 2)));
        var steps = new FxStep(FxOp.Aten, 0, Call: call).TupleResults() ??
            throw new InvalidDataException("A packed projection must return a triple.");
        FxRegion region = new(0, 2, steps, [2, 3, 4]);
        var inputs = Data(2, 3, 2, 4);
        var binding = FxBinding.ForExecution(region, inputs, 4096, false, default);
        if (!binding.Program.SharesPackedAttention(1) || !binding.Program.SharesPackedAttention(2) ||
            binding.Program.Steps.Any(s => !ReferenceEquals(s.Contract?.Schema, schema)))
            throw new InvalidDataException("Packed projections lost their exact source contract.");
        var actual = new FxRegionExecutor(runtime, default, 4096).Execute(region, inputs, default);
        if (Verify(inputs, actual, 2) != 0) throw new InvalidDataException("Incorrect packed attention projection.");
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
        foreach (int heads in new[] { 1, 3 })
        foreach (int width in new[] { 1, 3, 8 })
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var inputs = Data(2, width == 1 ? 1 : 5, heads, width);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var nodes = inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            var target = f.Attr(f.Attr(aten, Name), "default");
            var node = f.Invoke(graph, "call_function", target, f.Tuple([nodes[0], nodes[1], f.Integer(heads)]));
            var get = f.Attr(f.Import("operator"), "getitem");
            nint Port(int index) => f.Invoke(graph, "call_function", get, f.Tuple([node, f.Integer(index)]));
            f.Invoke(graph, "output", f.Tuple([Port(-3), Port(-2), Port(2)]));
            var plan = compiler.Read(f, calls, module);
            var binding = FxBinding.ForExecution(plan.Region, inputs, 1 << 20, false, default);
            if (!plan.TupleResult || !binding.Program.SharesPackedAttention(1) || !binding.Program.SharesPackedAttention(2) ||
                binding.Program.Steps.Any(s => s.Contract?.Schema?.Name != Name))
                throw new InvalidDataException("Packed projection identity lost.");
            var native = f.Call(target, codec.Write(inputs[0]), codec.Write(inputs[1]), f.Integer(heads));
            var actual = executor.Execute(plan.Region, inputs, default);
            if (Frame.Count(native) != 3 || !(Verify(inputs, actual, heads) <= 1e-6f))
                throw new InvalidDataException("Packed projection independent reference failed.");
            int budget = 1 << 20;
            for (int port = 0; port < 3; ++port)
            {
                var expected = codec.Read(f.Invoke(f.Item(native, port), "contiguous"), ref budget);
                if (expected.Type != actual[port].Type || !expected.Shape.SequenceEqual(actual[port].Shape))
                    throw new InvalidDataException("Incorrect QKV projection shape.");
                var reference = MemoryMarshal.Cast<byte, float>(expected.Data);
                var result = MemoryMarshal.Cast<byte, float>(actual[port].Data);
                for (int i = 0; i < reference.Length; ++i)
                {
                    float error = Math.Abs(reference[i] - result[i]);
                    if (!(error <= 1e-6f)) throw new InvalidDataException($"QKV {calls}, output {port}, element {i}: " +
                        $"expected {reference[i]:R}, received {result[i]:R}.");
                    maximum = Math.Max(maximum, error);
                }
                values += result.Length;
            }
            ++calls;
        }
        if (calls != Count) throw new InvalidDataException("Missing packed projection case.");
        Console.Error.WriteLine($"PASS {calls} FX/IPC packed QKV triples, {values} values, maximum error {maximum:R} vs PyTorch.");
    }

    private static FxTensor[] Data(int batch, int tokens, int heads, int channels)
    {
        int width = heads * channels * 3;
        return [Values([batch, tokens, width], 3), Values([width], 5)];

        static FxTensor Values(int[] shape, int seed)
        {
            float[] values = [.. Enumerable.Range(0, shape.Aggregate(1, (a, b) => a * b))
                .Select(i => ((i * seed + 3) % 17 - 8) * .25f)];
            return new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        }
    }

    private static float Verify(FxTensor[] inputs, IReadOnlyList<FxTensor> outputs, int heads)
    {
        if (outputs.Count != 3) throw new InvalidDataException("A packed attention projection dropped an output.");
        int batch = inputs[0].Shape[0], tokens = inputs[0].Shape[1], channels = inputs[0].Shape[2] / (3 * heads);
        var x = MemoryMarshal.Cast<byte, float>(inputs[0].Data);
        var bias = MemoryMarshal.Cast<byte, float>(inputs[1].Data);
        float maximum = 0;
        for (int port = 0; port < 3; ++port)
        {
            if (outputs[port].Type != FxElementType.Float32 ||
                !outputs[port].Shape.SequenceEqual([batch, heads, tokens, channels]))
                throw new InvalidDataException("A packed projection changed its declared shape or type.");
            var actual = MemoryMarshal.Cast<byte, float>(outputs[port].Data);
            for (int i = 0; i < actual.Length; ++i)
            {
                int channel = i % channels;
                int token = i / channels % tokens;
                int head = i / channels / tokens % heads;
                int row = i / channels / tokens / heads;
                int column = (port * heads + head) * channels + channel;
                double value = x[(row * tokens + token) * bias.Length + column] + bias[column];
                float expected = (float)(port == 0 ? value / Math.Sqrt(channels) : value);
                maximum = Math.Max(maximum, Math.Abs(expected - actual[i]));
            }
        }
        return maximum;
    }
}
