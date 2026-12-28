using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class StructuredMatrixOracle
{
    internal const int Count = 6;
    private const int M = 32, K = 128, Limit = 1 << 20;
    private const string Pack = "_to_sparse_semi_structured", Product = "_sparse_semi_structured_mm",
        Add = "_sparse_semi_structured_addmm", Linear = "_sparse_semi_structured_linear",
        Compress = "_cslt_compress", Paired = "_cslt_sparse_mm";
    private static readonly string[] Names = [Pack, Product, Add, Linear, Compress, Paired];

    private sealed record Example(FxTensor[] Inputs, FxTensor[] Expected, FxTensor Dense, FxTensor Right);

    private static FxTensor Ints(int[] shape, int[] data) =>
        new(FxElementType.Int32, shape, MemoryMarshal.AsBytes(data.AsSpan()).ToArray());

    private static Example Sample(string name)
    {
        int n = name == Compress ? 16 : name == Linear ? 80 : 64;
        byte[] dense = new byte[M * K], values = new byte[M * K / 2], right = new byte[K * n], transposed = new byte[n * K];
        int[] metadata = new int[M * K / 32], bias = new int[M], output = new int[M * n];
        int[] positions = [4, 8, 9, 12, 13, 14];
        for (int i = 0; i < M; ++i)
        {
            bias[i] = i - 21;
            for (int j = 0; j < K / 4; ++j)
            {
                int pair = positions[(i + 5 * j) % 6];
                byte x = unchecked((byte)(-1 - (i * 3 + j) % 128));
                byte y = (byte)(1 + (i + j * 7) % 127);
                dense[i * K + j * 4 + (pair & 3)] = x;
                dense[i * K + j * 4 + (pair >> 2)] = y;
                values[i * (K / 2) + 2 * j] = x;
                values[i * (K / 2) + 2 * j + 1] = y;
                int col = j / 8;
                int row = i / 16 * 16 + i % 8 * 2 + i % 16 / 8;
                int delta = col % 2 - row % 2;
                metadata[(col - delta) / 2 * (M * 2) + (row + delta) * 2 + (col - delta) % 2] |= pair << (j % 8 * 4);
            }
        }
        for (int j = 0; j < K; ++j)
            for (int l = 0; l < n; ++l)
                transposed[l * K + j] = right[j * n + l] = unchecked((byte)((11 * j + l * 3) % 255 - 128));
        for (int i = 0; i < M; ++i)
            for (int l = 0; l < n; ++l)
            {
                int sum = name == Add ? bias[i] : 0;
                for (int j = 0; j < K; ++j)
                    sum += unchecked((sbyte)dense[i * K + j]) * unchecked((sbyte)right[j * n + l]);
                output[name == Linear ? l * M + i : i * n + l] = sum;
            }
        var a = new FxTensor(FxElementType.Int8, [M, K], dense);
        var b = new FxTensor(FxElementType.Int8, [K, n], right);
        var v = new FxTensor(FxElementType.Int8, [M, K / 2], values);
        var idx = Ints([M, K / 32], metadata);
        FxTensor[] operands = name switch
        {
            Pack => [a],
            Product => [v, idx, b],
            Add => [Ints([M], bias), v, idx, b],
            Linear => [new(FxElementType.Int8, [n, K], transposed), v, idx],
            Compress or Paired => [a, b],
            _ => throw Invalid()
        };
        return new(operands, name == Pack ? [v, idx] : [Ints(name == Linear ? [n, M] : [M, n], output)], a, b);
    }

    private static void Compare(IReadOnlyList<FxTensor> actual, FxTensor[] expected)
    {
        if (actual.Count != expected.Length) throw Invalid();
        for (int i = 0; i < actual.Count; i++)
            if (actual[i].Type != expected[i].Type || !actual[i].Shape.SequenceEqual(expected[i].Shape) ||
                !actual[i].Data.AsSpan().SequenceEqual(expected[i].Data)) throw Invalid();
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        string name = schema.Name;
        var sample = Sample(name);
        int n = sample.Inputs.Length;
        var type = new AtenArguments(new AtenType("out_dtype", ScalarType.Int32));
        FxStep[] steps = name switch
        {
            Pack => new FxStep(FxOp.Aten, 0, Call: new(name, "", [0], new())).TupleResults()!,
            Compress or Paired => [
                new(FxOp.Aten, 0, Call: new(Compress, "", [0], new())),
                new(FxOp.Aten, 2, Call: new(Paired, "", [2, 1], type))],
            _ => [new(FxOp.Aten, 0, Call: new(name, "", [.. Enumerable.Range(0, n)], type))]
        };
        var program = new FxRegion(0, n, steps, name == Pack ? [1, 2] : [n + steps.Length - 1]);
        var binding = FxBinding.ForExecution(program, sample.Inputs, Limit, false, default);
        if (binding.Program.Steps.Length != sample.Expected.Length ||
            binding.Program.Steps.Any(s => s.Operation is not MatrixRoutine { Structured: true })) throw Invalid();
        Compare(new FxRegionExecutor(runtime, default, Limit).Execute(program, sample.Inputs, default), sample.Expected);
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
        var dtype = lifetime.Attr(torch, "int32");
        var convert = lifetime.Import("torch.sparse._semi_structured_conversions");
        int calls = 0;
        foreach (var name in Names)
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var sample = Sample(name);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var args = sample.Inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"x{i}"))).ToArray();
            nint Node(string op, nint[] inputs, bool product = false)
            {
                var function = f.Attr(f.Attr(aten, op), "default");
                var options = f.Own(Api.PyDict_New());
                if (product && Api.PyDict_SetItemString(options, "out_dtype", dtype) != 0) throw Frame.Failed();
                return f.Invoke(graph, "call_function", function, f.Tuple(inputs), options);
            }
            if (name == Pack)
            {
                var pair = Node(Pack, args);
                var get = f.Attr(f.Import("operator"), "getitem");
                nint Pick(int port) => f.Invoke(graph, "call_function", get, f.Tuple([pair, f.Integer(port)]));
                f.Invoke(graph, "output", f.Tuple([Pick(0), Pick(1)]));
            }
            else
            {
                if (name is Compress or Paired) args[0] = Node(Compress, [args[0]]);
                f.Invoke(graph, "output", Node(name == Compress ? Paired : name, args, true));
            }
            var plan = compiler.Read(f, ++calls, module);
            var actual = executor.Execute(plan.Region, sample.Inputs, default);
            Compare(actual, sample.Expected);

            // The public CUTLASS converter runs on CPU. The cuSPARSELt pair
            // has no observable intermediate, so only its dense product is compared.
            int remaining = Limit;
            var a = codec.Write(sample.Dense);
            if (name == Pack)
            {
                var native = f.Invoke(convert, "sparse_semi_structured_from_dense_cutlass", a);
                Compare(actual, [codec.Read(f.Item(native, 0), ref remaining), codec.Read(f.Item(native, 1), ref remaining)]);
                continue;
            }
            if (name is not (Compress or Paired))
            {
                int v = name == Product ? 0 : 1;
                a = f.Invoke(convert, "sparse_semi_structured_to_dense_cutlass",
                    codec.Write(sample.Inputs[v]), codec.Write(sample.Inputs[v + 1]));
            }
            var b = codec.Write(sample.Right);
            var expected = f.Invoke(torch, "mm", f.Invoke(a, "int"), f.Invoke(b, "int"));
            if (name == Add)
                expected = f.Invoke(torch, "add", expected, f.Invoke(codec.Write(sample.Inputs[0]), "unsqueeze", f.Integer(1)));
            if (name == Linear) expected = f.Invoke(f.Invoke(expected, "t"), "contiguous");
            Compare(actual, [codec.Read(expected, ref remaining)]);
        }
        Console.Error.WriteLine($"PASS {calls} exact 2:4 references, public CUTLASS codec and composed Int32 products. No CUDA execution.");
    }

    private static InvalidDataException Invalid() => new("Invalid signed 2:4 result or binding.");
}
