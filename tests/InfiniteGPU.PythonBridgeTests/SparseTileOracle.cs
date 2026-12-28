using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class SparseTileOracle
{
    internal const int Count = 3;
    private const int Rows = 64, Columns = 128, Limit = 1 << 20;
    private const string Choose = "_sparse_semi_structured_tile", Pack = "_sparse_semi_structured_apply",
        Dense = "_sparse_semi_structured_apply_dense";

    private static bool Keep(int y, int x) =>
        ((y + x / 4) % 4 < 2) == ((x + y / 4) % 4 < 2);

    private static FxTensor Bitmap(Func<int, int, bool> selected)
    {
        byte[] bits = new byte[Rows * Columns / 8];
        int offset = 0;
        for (int row = 0; row < Rows; row += 8)
        for (int column = 0; column < Columns; column += 8)
        for (int y = row; y < row + 8; y += 4)
        for (int x = column; x < column + 8; x += 4)
        {
            for (int bit = 0; bit < 16; ++bit)
                if (selected(y + bit / 4, x + bit % 4))
                    bits[offset + bit / 8] |= (byte)(1 << (bit % 8));
            offset += 2;
        }
        return new(FxElementType.UInt8, [Rows / 8, Columns / 8, 8], bits);
    }

    private static FxTensor Source(FxElementType type)
    {
        ushort[] values = new ushort[Rows * Columns];
        for (int y = 0; y < Rows; ++y)
        for (int x = 0; x < Columns; ++x)
        {
            int v = 1 + x % 4 + 4 * (y % 4) + (Keep(y, x) ? 32 : 0);
            values[y * Columns + x] = type == FxElementType.Float16 ? BitConverter.HalfToUInt16Bits((Half)v) :
                (ushort)(BitConverter.SingleToUInt32Bits(v) >> 16);
        }
        return new(type, [Rows, Columns], MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    }

    private static FxTensor[] Sample(string name) =>
        name == Choose ? [Source(FxElementType.Float16)] : [Source(FxElementType.BFloat16), Bitmap(Keep)];

    private static FxTensor[] Expected(string name, FxTensor source)
    {
        var dense = MemoryMarshal.Cast<byte, ushort>(source.Data.AsSpan()).ToArray();
        if (name == Dense)
        {
            for (int i = 0; i < dense.Length; ++i)
                if (!Keep(i / Columns, i % Columns)) dense[i] = 0;
            return [new(source.Type, source.Shape, MemoryMarshal.AsBytes(dense.AsSpan()).ToArray())];
        }
        var result = new List<FxTensor>();
        foreach (bool transpose in new[] { false, true })
        {
            int m = transpose ? Columns : Rows, k = transpose ? Rows : Columns;
            ushort[] values = new ushort[m * k / 2], meta = new ushort[m * k / 16];
            int cursor = 0;
            for (int y = 0; y < m; ++y)
            for (int x = 0; x < k; x += 16)
            {
                int word = 0, shift = 0;
                for (int i = x; i < x + 16; ++i)
                {
                    (int r, int c) = transpose ? (i, y) : (y, i);
                    if (!Keep(r, c)) continue;
                    values[cursor++] = dense[r * Columns + c];
                    word |= (i % 4) << shift;
                    shift += 2;
                }
                // Independent reindexing per torch.sparse's public CUTLASS converter.
                int column = x / 16, row = y / 32 * 32 + y % 8 * 4 + y % 32 / 8;
                if (column % 2 != row % 2)
                {
                    row ^= 1;
                    column ^= 1;
                }
                meta[(row * 2 + column % 2) * (k / 32) + column / 2] = (ushort)word;
            }
            result.Add(new(source.Type, [m, k / 2], MemoryMarshal.AsBytes(values.AsSpan()).ToArray()));
            if (name == Choose)
                result.Add(new(FxElementType.Int16, [m, 2, k / 32], MemoryMarshal.AsBytes(meta.AsSpan()).ToArray()));
        }
        if (name == Choose) result.Add(Bitmap(Keep));
        return [.. result];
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
        var sample = Sample(schema.Name);
        var step = new FxStep(FxOp.Aten, 0,
            Call: new(schema.Name, "", [.. Enumerable.Range(0, sample.Length)], new()));
        var steps = step.TupleResults() ?? [step];
        var program = new FxRegion(0, sample.Length, steps, [.. Enumerable.Range(sample.Length, steps.Length)]);
        var binding = FxBinding.ForExecution(program, sample, Limit, false, default);
        if (binding.Program.Steps.Length != schema.Outputs.Length ||
            binding.Program.Steps.Any(s => s.Operation is not MatrixRoutine { Tiled: true })) throw Invalid();
        Compare(new FxRegionExecutor(runtime, default, Limit).Execute(program, sample, default),
            Expected(schema.Name, sample[0]));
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
        var convert = lifetime.Import("torch.sparse._semi_structured_conversions");
        int calls = 0;
        foreach (string name in new[] { Choose, Pack, Dense })
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var sample = Sample(name);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var args = sample.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"x{i}"))).ToArray();
            var op = f.Attr(f.Attr(aten, name), "default");
            var result = f.Invoke(graph, "call_function", op, f.Tuple(args));
            if (name == Dense) f.Invoke(graph, "output", result);
            else
            {
                var get = f.Attr(f.Import("operator"), "getitem");
                nint Pick(int port) => f.Invoke(graph, "call_function", get, f.Tuple([result, f.Integer(port)]));
                f.Invoke(graph, "output", f.Tuple([.. Enumerable.Range(0, name == Choose ? 5 : 2).Select(Pick)]));
            }
            var plan = compiler.Read(f, ++calls, module);
            var actual = executor.Execute(plan.Region, sample, default);
            Compare(actual, Expected(name, sample[0]));

            // Public CPU helpers sort ties differently from CUDA. This profile
            // requires 16 distinct keys and exactly eight selections per tile.
            int remaining = Limit;
            var input = codec.Write(sample[0]);
            var sparse = f.Invoke(convert, "_sparse_semi_structured_tile", f.Invoke(input, "clone"));
            var mask = f.Invoke(sparse, "bool");
            var selection = codec.Read(mask, ref remaining);
            var bits = Bitmap((r,c) => selection.Data[r * Columns + c] != 0);
            if (name != Choose) Compare([sample[1]], [bits]);
            if (name == Dense)
            {
                Compare(actual, [codec.Read(f.Invoke(torch, "mul", input, mask), ref remaining)]);
                continue;
            }

            var expected = new List<FxTensor>();
            foreach (bool transpose in new[] { false, true })
            {
                var matrix = transpose ? f.Invoke(f.Invoke(sparse, "t"), "contiguous") : sparse;
                var native = f.Invoke(convert, "sparse_semi_structured_from_dense_cutlass", matrix);
                expected.Add(codec.Read(f.Invoke(f.Item(native, 0), "contiguous"), ref remaining));
                if (name != Choose) continue;
                int m = transpose ? Columns : Rows, k = transpose ? Rows : Columns;
                var panels = f.Invoke(f.Item(native, 1), "view", f.Integer(k / 32), f.Integer(m), f.Integer(2));
                var metadata = f.Invoke(panels, "permute", f.Integer(1), f.Integer(2), f.Integer(0));
                var stride = f.Invoke(metadata, "stride");
                var rebuilt = f.Invoke(codec.Write(actual[expected.Count]), "stride");
                if (!f.Items(stride, 3).Select(Frame.Int32).SequenceEqual(f.Items(rebuilt, 3).Select(Frame.Int32)))
                    throw Invalid();
                expected.Add(codec.Read(f.Invoke(metadata, "contiguous"), ref remaining));
            }
            if (name == Choose) expected.Add(bits);
            Compare(actual, [.. expected]);
        }
        Console.Error.WriteLine($"PASS {calls} exact 2:4 tile projections and applications via CPU torch.sparse, no CUDA execution.");
    }

    private static InvalidDataException Invalid() => new("Invalid 2:4 tile or transposed metadata.");
}

