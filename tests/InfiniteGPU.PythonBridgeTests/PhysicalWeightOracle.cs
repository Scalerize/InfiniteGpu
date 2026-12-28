using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class PhysicalWeightOracle
{
    internal const int Count = 4;
    private const int M = 3, K = 128, N = 64, Group = 32, Limit = 1 << 20;
    private const string Mixed = "_mixed_dtypes_linear", Separate = "_weight_int4pack_mm_with_scales_and_zeros";
    private sealed record Example(FxTensor[] Inputs, FxTensor Weights, FxTensor Expected);

    private static FxTensor Reals(FxElementType type, int[] shape, float[] values)
    {
        if (type == FxElementType.Float32)
            return new(type, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        var raw = new ushort[values.Length];
        for (int i = 0; i < values.Length; ++i)
        {
            if (type == FxElementType.Float16) raw[i] = BitConverter.HalfToUInt16Bits((Half)values[i]);
            else
            {
                var bits = BitConverter.SingleToUInt32Bits(values[i]);
                raw[i] = checked((ushort)(bits >> 16));
                if ((bits & 65535) != 0) throw Invalid();
            }
        }
        return new(type, shape, MemoryMarshal.AsBytes(raw.AsSpan()).ToArray());
    }

    // Independent forward layout using the public PyTorch 2.10 permutation,
    // column interleave and signed-to-biased conversion (CUDA helper).
    private static byte[] Cutlass(int[] codes, bool narrow)
    {
        int depth = narrow ? K / 2 : K;
        int tile = narrow ? 4 : 2;
        int[] permute = narrow ? [0,4,8,12,1,5,9,13,2,6,10,14,3,7,11,15]
            : [0,1,4,5,8,9,12,13,2,3,6,7,10,11,14,15];
        var bytes = new byte[N * depth];
        for (int j = 0; j < N; ++j)
        for (int position = 0; position < depth; ++position)
        {
            int p = position / 16 * 16 + permute[position % 16];
            int column = p / 4;
            int word = j / tile * (depth / 4 * tile) + column / (32 / tile) * 32 +
                j % tile * (32 / tile) + column % (32 / tile);
            int k = j * K + (narrow ? 2 * position : position);
            bytes[4 * word + p % 4] = narrow
                ? (byte)((codes[k] + 8) | ((codes[k + 1] + 8) << 4))
                : (byte)(codes[k] + 128);
        }

        for (int i = 0; i < bytes.Length; i += 4)
        {
            if (!narrow)
            {
                (bytes[i + 1], bytes[i + 2]) = (bytes[i + 2], bytes[i + 1]);
                continue;
            }
            int a = bytes[i], b = bytes[i + 1], c = bytes[i + 2], d = bytes[i + 3];
            bytes[i] = (byte)((a & 15) | ((b & 15) << 4));
            bytes[i + 1] = (byte)((c & 15) | ((d & 15) << 4));
            bytes[i + 2] = (byte)((a >> 4) | (b & 240));
            bytes[i + 3] = (byte)((c >> 4) | (d & 240));
        }
        return bytes;
    }

    private static Example Sample(bool separate, bool narrow)
    {
        var type = separate ? FxElementType.Float32 : narrow ? FxElementType.BFloat16 : FxElementType.Float16;
        var x = new float[M * K];
        for (int i = 0; i < x.Length; ++i)
            x[i] = i % 17 == i / K ? (i % 2 == 0 ? 1f : -1f) : 0f;
        int[] codes = new int[N * K];
        float[] scales = new float[(separate ? K / Group : 1) * N];
        sbyte[] zeros = new sbyte[scales.Length];
        for (int i = 0; i < scales.Length; ++i)
        {
            scales[i] = i % 3 == 0 ? .5f : 1f;
            zeros[i] = (sbyte)(i % 13 - 3);
        }
        float[] matrix = new float[K * N];
        for (int j = 0; j < N; ++j)
        for (int k = 0; k < K; ++k)
        {
            int key = j * 7 + k * 5 + k / 8 * 3 + j / 2;
            int code = separate ? key % 16 : narrow ? key % 16 - 8 : key % 256 - 128;
            codes[j * K + k] = code;
            int slot = separate ? k / Group * N + j : j;
            matrix[k * N + j] = scales[slot] * (code - (separate ? zeros[slot] : 0));
        }

        List<FxTensor> inputs = [Reals(type, [M,K], x)];
        float[] bias = Enumerable.Range(0, N).Select(i => (float)(i % 5 - 2)).ToArray();
        if (separate)
        {
            var words = new uint[codes.Length / 8];
            for (int i = 0; i < codes.Length; ++i) words[i / 8] |= (uint)codes[i] << (4 * (i % 8));
            inputs.Add(new(FxElementType.Int32, [N, K/8], MemoryMarshal.AsBytes(words.AsSpan()).ToArray()));
            inputs.Add(Reals(type, [K/Group,N], scales));
            inputs.Add(new(FxElementType.Int8, [K/Group,N], MemoryMarshal.AsBytes(zeros.AsSpan()).ToArray()));
        }
        else
        {
            inputs.Add(new(FxElementType.UInt8, [K, narrow ? N / 2 : N], Cutlass(codes, narrow)));
            inputs.Add(Reals(type, [N], scales));
            if (narrow) inputs.Add(Reals(type, [N], bias));
        }
        float[] result = new float[M * N];
        for (int i = 0; i < M; ++i)
        for (int j = 0; j < N; ++j)
        {
            float sum = 0;
            for (int k = 0; k < K; ++k) sum += x[i * K + k] * matrix[k * N + j];
            result[i * N + j] = narrow && !separate ? Math.Max(0, sum + bias[j]) : sum;
        }
        return new([.. inputs], Reals(FxElementType.Float32, [K,N], matrix), Reals(type, [M,N], result));
    }

    private static void Compare(FxTensor actual, FxTensor expected)
    {
        if (actual.Type != expected.Type || !actual.Shape.SequenceEqual(expected.Shape) ||
            !actual.Data.AsSpan().SequenceEqual(expected.Data)) throw Invalid();
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        bool separate = schema.Name == Separate;
        var sample = Sample(separate, false);
        int n = sample.Inputs.Length;
        var args = separate ? new AtenArguments(new AtenInteger("qGroupSize", Group)) : new AtenArguments();
        var program = new FxRegion(0, n, [new(FxOp.Aten, 0,
            Call: new(schema.Name, "", [.. Enumerable.Range(0, n)], args))], [n]);
        Compare(new FxRegionExecutor(runtime, default, Limit).Execute(program, sample.Inputs, default).Single(), sample.Expected);
    }

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var lifetime = new Frame();
        var torch = lifetime.Import("torch");
        var aten = lifetime.Attr(lifetime.Attr(torch, "ops"), "aten");
        var compiler = new FxCompiler(lifetime, torch);
        int calls = 0;
        foreach (var (name, narrow, silu) in new[]
            { (Mixed, false, false), (Mixed, true, false), (Mixed, true, true), (Separate, false, false) })
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var sample = Sample(name == Separate, narrow);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var args = sample.Inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"x{i}"))).ToArray();
            var op = f.Attr(f.Attr(aten, name), "default");
            var options = f.Own(Api.PyDict_New());
            if (narrow && (Api.PyDict_SetItemString(options, "bias", args[3]) != 0 ||
                Api.PyDict_SetItemString(options, "activation", f.String(silu ? "silu" : "relu")) != 0)) throw Frame.Failed();
            nint[] positional = name == Separate ? [args[0], args[1], f.Integer(Group), args[2], args[3]]
                : [args[0], args[1], args[2]];
            var result = f.Invoke(graph, "call_function", op, f.Tuple(positional), options);
            f.Invoke(graph, "output", result);
            var plan = compiler.Read(f, ++calls, module);
            var actual = executor.Execute(plan.Region, sample.Inputs, default).Single();
            if (!silu) Compare(actual, sample.Expected);

            var input = codec.Write(sample.Inputs[0]);
            var expected = f.Invoke(torch, "mm", f.Invoke(input, "float"), codec.Write(sample.Weights));
            if (narrow)
            {
                expected = f.Invoke(torch, "add", expected, f.Invoke(codec.Write(sample.Inputs[3]), "float"));
                expected = silu ? f.Invoke(f.Import("torch.nn.functional"), "silu", expected)
                    : f.Invoke(torch, "relu", expected);
            }
            expected = f.Invoke(expected, "to", f.Attr(input, "dtype"));
            int remaining = Limit;
            Compare(actual, codec.Read(expected, ref remaining));
        }
        Console.Error.WriteLine($"PASS {calls} exact grouped U4 and CUTLASS S4/S8 physical products versus CPU torch.mm. No CUDA or XPU execution.");
    }

    private static InvalidDataException Invalid() => new("Invalid quantized matrix product.");
}

