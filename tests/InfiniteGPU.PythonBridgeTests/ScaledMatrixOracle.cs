using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ScaledMatrixOracle
{
    internal const int Count = 6;
    internal const int Writes = 2;
    private const int M = 16, K = 32, N = 16, Groups = 2, Limit = 1 << 20;
    private static readonly (string Name, string Overload)[] Profiles =
        [("_scaled_mm", ""), ("_scaled_mm", "out"), ("_scaled_grouped_mm", ""),
            ("_scaled_mm_v2", ""), ("_scaled_mm_v2", "out"), ("_scaled_grouped_mm_v2", "")];
    private static bool Grouped(string name) => name is "_scaled_grouped_mm" or "_scaled_grouped_mm_v2";

    private sealed record Example(FxTensor[] Inputs, FxTensor Expected);

    private static Example Sample(bool group, bool second)
    {
        int g = group ? Groups : 1;
        byte[] codes = [0x00, 0x80, 0x38, 0xb8, 0x30, 0xb0, 0xb8, 0x38];
        float[] numbers = [0f, -0f, 1, -1, .5f, -.5f, -1, 1];
        int A(int i) => (i * 3 + i / 13 + (second ? 5 : 1)) % codes.Length;
        int B(int i) => (i * 5 + i / 7 + 4) % codes.Length;
        byte[] left = [.. Enumerable.Range(0, g * M * K).Select(i => codes[A(i)])];
        byte[] right = [.. Enumerable.Range(0, g * K * N).Select(i => codes[B(i)])];
        float[] scalesA = [.. Enumerable.Range(0, group ? g * M : 1).Select(i => 0.125f * (1 << (i % 3)))];
        float[] scalesB = [.. Enumerable.Range(0, group ? g * N : 1).Select(i => .25f * (1 << (i % 2)))];
        FxTensor[] operands = [
            new(FxElementType.Float8E4M3FN, group ? [g, M, K] : [M, K], left),
            new(FxElementType.Float8E4M3FN, group ? [g, K, N] : [K, N], right),
            new(FxElementType.Float32, group ? [g, M] : [1], MemoryMarshal.AsBytes(scalesA.AsSpan()).ToArray()),
            new(FxElementType.Float32, group ? [g, N] : [1], MemoryMarshal.AsBytes(scalesB.AsSpan()).ToArray())];
        byte[] expected = new byte[g * M * N * (group ? 2 : 4)];
        for (int batch = 0; batch < g; ++batch)
            for (int i = 0; i < M; ++i)
                for (int j = 0; j < N; ++j)
                {
                    float sum = 0;
                    for (int k = 0; k < K; ++k)
                        sum += numbers[A((batch * M + i) * K + k)] * numbers[B((batch * K + k) * N + j)];
                    int index = (batch * M + i) * N + j;
                    if (group)
                    {
                        sum *= scalesA[batch * M + i] * scalesB[batch * N + j];
                        int bits = BitConverter.SingleToInt32Bits(sum);
                        if ((bits & 65535) != 0) throw Invalid();
                        MemoryMarshal.Cast<byte, short>(expected)[index] = unchecked((short)(bits >> 16));
                    }
                    else MemoryMarshal.Cast<byte, float>(expected)[index] = sum * scalesA[0] * scalesB[0];
                }
        return new(operands, new(group ? FxElementType.BFloat16 : FxElementType.Float32,
            group ? [g, M, N] : [M, N], expected));
    }

    private static void Compare(FxTensor expected, FxTensor actual)
    {
        if (expected.Type != actual.Type || !expected.Shape.SequenceEqual(actual.Shape) ||
            !expected.Data.AsSpan().SequenceEqual(actual.Data)) throw Invalid();
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        bool v2 = schema.Name.EndsWith("_v2", StringComparison.Ordinal), group = Grouped(schema.Name);
        var settings = new List<AtenArgument> { new AtenType("out_dtype", group ? ScalarType.BFloat16 : ScalarType.Float32) };
        if (v2)
            foreach (string side in new[] { "a", "b" })
            {
                settings.Add(new AtenIntegers("recipe_" + side, [group ? 1 : 0]));
                settings.Add(new AtenIntegers("swizzle_" + side, [0]));
            }
        var sample = Sample(group, v2);
        var steps = new List<FxStep>();
        if (schema.WritesState)
            steps.Add(new(FxOp.Aten, 2, Call: new("new_zeros", "", [2], new(new AtenIntegers("size", [M, N])))));
        steps.Add(new(FxOp.Aten, 0, Call: new(schema.Name, schema.Overload,
            schema.WritesState ? [0,1,2,3,4] : [0,1,2,3], new([.. settings]))));
        if (schema.WritesState) steps.Add(new(FxOp.Aten, 5, Call: new("clone", "", [5], new())));
        var graph = new FxRegion(0, 4, steps, [3 + steps.Count]);
        var actual = new FxRegionExecutor(runtime, default, Limit).Execute(graph, sample.Inputs, default);
        Compare(sample.Expected, actual.Single());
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
        var none = lifetime.Attr(lifetime.Import("builtins"), "None");
        var list = lifetime.Attr(lifetime.Import("builtins"), "list");
        int calls = 0;
        foreach (var (name, overload) in Profiles)
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            bool v2 = name.EndsWith("_v2", StringComparison.Ordinal), group = Grouped(name);
            var sample = Sample(group, v2);
            var dtype = f.Attr(torch, group ? "bfloat16" : "float32");
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var x = sample.Inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"x{i}"))).ToArray();
            nint Node(string op, string variant, nint[] args, nint options) =>
                f.Invoke(graph, "call_function", f.Attr(f.Attr(aten, op), variant), f.Tuple(args), options);
            nint One(nint v) => f.Call(list, f.Tuple([v]));
            var kwargs = f.Own(Api.PyDict_New());
            if (Api.PyDict_SetItemString(kwargs, "out_dtype", dtype) != 0) throw Frame.Failed();
            if (overload == "out")
            {
                var storage = Node("new_zeros", "default", [x[2], f.Tuple([f.Integer(M), f.Integer(N)])], f.Own(Api.PyDict_New()));
                if (Api.PyDict_SetItemString(kwargs, "out", storage) != 0) throw Frame.Failed();
            }
            nint[] args = v2 ? [x[0], x[1], One(x[2]), One(f.Integer(group ? 1 : 0)), One(f.Integer(0)),
                One(x[3]), One(f.Integer(group ? 1 : 0)), One(f.Integer(0)), none] : x;
            var product = Node(name, overload == "" ? "default" : overload, args, kwargs);
            if (overload == "out") product = Node("clone", "default", [product], f.Own(Api.PyDict_New()));
            f.Invoke(graph, "output", product);
            var plan = compiler.Read(f, ++calls, module);
            var actual = executor.Execute(plan.Region, sample.Inputs, default).Single();
            Compare(sample.Expected, actual);

            // True E4M3FN inputs. The Windows reference executes the equivalent
            // floating-point composition without suggesting CUDA availability.
            var values = sample.Inputs.Select(codec.Write).ToArray();
            int remaining = Limit;
            for (int i = 0; i < values.Length; ++i) Compare(sample.Inputs[i], codec.Read(values[i], ref remaining));
            var reference = f.Invoke(torch, group ? "bmm" : "mm", f.Invoke(values[0], "float"), f.Invoke(values[1], "float"));
            var scaleA = group ? f.Invoke(values[2], "unsqueeze", f.Integer(2)) : values[2];
            var scaleB = group ? f.Invoke(values[3], "unsqueeze", f.Integer(1)) : values[3];
            reference = f.Invoke(torch, "mul", f.Invoke(torch, "mul", reference, scaleA), scaleB);
            Compare(actual, codec.Read(f.Invoke(reference, "to", dtype), ref remaining));
        }
        CheckStorage(lifetime, torch);
        Console.Error.WriteLine($"PASS {calls} exact E4M3FN products vs CPU mm/bmm, FP32/BF16 outputs and signed byte round trips.");
    }

    private static void CheckStorage(Frame f, nint torch)
    {
        var codec = new Tensors(f, torch);
        int limit = Limit;
        foreach (var type in new[] { FxElementType.Float8E4M3FN, FxElementType.Float16, FxElementType.BFloat16 })
        {
            int count = type == FxElementType.Float8E4M3FN ? 256 : 65536;
            byte[] data = new byte[FxTensor.ByteCount(type, [count])];
            for (int i = 0; i < count; ++i)
                if (count == 256) data[i] = (byte)i;
                else MemoryMarshal.Cast<byte, ushort>(data)[i] = (ushort)i;
            var input = new FxTensor(type, [count], data);
            Compare(input, codec.Read(codec.Write(input), ref limit));
        }
    }

    private static InvalidDataException Invalid() => new("Incorrect scaled product or low precision storage.");
}
