using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class QuantizedCellOracle
{
    private const int M = 3, K = 13, H = 17;
    private const string Pack = "fbgemm_pack_quantized_matrix";
    private const string Gru = "quantized_gru_cell", Lstm = "quantized_lstm_cell";
    private const string Relu = "quantized_rnn_relu_cell", Tanh = "quantized_rnn_tanh_cell";
    private const double InputScale = .0625, RecurrentScale = .03125;
    private const int InputZero = -3, RecurrentZero = 4;
    private const int Budget = 1 << 20;

    internal static (FxRegion Program, FxTensor[] Inputs) Example(string name)
    {
        static FxTensor F(int[] dimensions, float[] values) =>
            new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        static FxTensor Activation(int features, int zero, float quantum)
        {
            float[] values = [.. Enumerable.Range(0, M * features).Select(i => (i % 41 - 20) * quantum)];
            values[0] = -zero * quantum;
            values[^1] = (255 - zero) * quantum;
            return F([M, features], values);
        }

        bool lstm = name == Lstm;
        int n = H * (name == Gru ? 3 : lstm ? 4 : 1);
        List<FxTensor> inputs = [Activation(K, 64, 1 / 64f), Activation(H, 176, 1 / 128f)];
        if (lstm) inputs.Add(Activation(H, 128, 1 / 256f));
        int b = inputs.Count;
        var offsets = new List<FxTensor>();
        for (int side = 0; side < 2; ++side)
        {
            int k = side == 0 ? K : H;
            int zero = side == 0 ? InputZero : RecurrentZero;
            sbyte[] w = [.. Enumerable.Range(0, n * k).Select(i => (sbyte)((13 * i + side * 5) % 21 - 10))];
            int[] corrections = new int[n];
            for (int i = 0; i < w.Length; ++i) corrections[i / k] += w[i] - zero;
            inputs.Add(new(FxElementType.Int8, [n, k], MemoryMarshal.AsBytes(w.AsSpan()).ToArray()));
            offsets.Add(new(FxElementType.Int32, [n], MemoryMarshal.AsBytes(corrections.AsSpan()).ToArray()));
        }
        inputs.Add(F([n], [.. Enumerable.Range(0, n).Select(i => (i - 7) * .0078125f)]));
        inputs.Add(F([n], [.. Enumerable.Range(0, n).Select(i => (9 - i) * .015625f)]));
        inputs.AddRange(offsets);
        int start = inputs.Count;
        var attributes = new AtenArguments(new AtenNumber("scale_ih", InputScale), new AtenNumber("scale_hh", RecurrentScale),
            new AtenInteger("zero_point_ih", InputZero), new AtenInteger("zero_point_hh", RecurrentZero));
        int[] operands = [.. Enumerable.Range(0, b + 4), start, start + 1, start - 2, start - 1];
        var cell = new FxAtenCall(name, "", operands, attributes);
        List<FxStep> steps =
        [
            new(FxOp.Aten, b, Call: new(Pack, "", [b], new())),
            new(FxOp.Aten, b + 1, Call: new(Pack, "", [b + 1], new())),
            new(FxOp.Aten, 0, Call: cell)
        ];
        if (lstm) steps.Add(new(FxOp.Aten, 0, Call: cell with { Output = 1 }));
        return (new(0, start, steps, lstm ? [start + 2, start + 3] : [start + 2]), [.. inputs]);
    }

    private static void Compare(FxTensor output, int row, int column, double expected)
    {
        if (output.Type != FxElementType.Float32 || output.Shape is not [M, H]) throw new InvalidDataException();
        float value = MemoryMarshal.Cast<byte, float>(output.Data)[row * H + column];
        if (!double.IsFinite(expected) || !float.IsFinite(value) || Math.Abs(value - expected) > 2e-6 * (1 + Math.Abs(expected)))
            throw new InvalidDataException($"Quantized cell at ({row}, {column}) differed from its FP32 reference.");
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var (program, inputs) = Example(schema.Name);
        var binding = FxBinding.ForExecution(program, inputs, Budget, false, default);
        if (binding.Program.Steps.Length != program.Steps.Count ||
            binding.Program.Steps.Take(2).Any(s => s.Operation is not MatrixRoutine { Function: MatrixFunction.DynamicInt8 }) ||
            binding.Program.Steps.Skip(2).Any(s => s.Contract?.Schema?.Name != schema.Name))
            throw new InvalidDataException("A packed projection was lost.");
        var actual = new FxRegionExecutor(runtime, default, Budget).Execute(program, inputs, default);
        CheckProjection(schema.Name, inputs, actual);
    }

    internal static void CheckProjection(string name, FxTensor[] inputs, IReadOnlyList<FxTensor> actual)
    {
        bool lstm = name == Lstm;
        int b = lstm ? 3 : 2;
        if (actual.Count != (lstm ? 2 : 1)) throw new InvalidDataException();
        static double Sigmoid(double value) => 1 / (1 + Math.Exp(-value));
        double Value(int i, int j) => MemoryMarshal.Cast<byte, float>(inputs[i].Data)[j];
        // Exact unsigned activation grid and independent double accumulation.
        double Dot(int row, int column, int side)
        {
            int k = side == 0 ? K : H;
            var w = MemoryMarshal.Cast<byte, sbyte>(inputs[b + side].Data);
            double result = Value(b + side + 2, column);
            for (int i = 0; i < k; ++i)
                result += Value(side, row * k + i) * (w[column * k + i] - (side == 0 ? InputZero : RecurrentZero)) *
                    (side == 0 ? InputScale : RecurrentScale);
            return result;
        }
        for (int r = 0; r < M; ++r)
        for (int c = 0; c < H; ++c)
        {
            double Pair(int k) => Dot(r, c + H * k, 0) + Dot(r, c + H * k, 1);
            double first = Pair(0), y;
            if (lstm)
            {
                double next = Sigmoid(Pair(1)) * Value(2, r * H + c) + Sigmoid(first) * Math.Tanh(Pair(2));
                Compare(actual[1], r, c, next);
                y = Sigmoid(Pair(3)) * Math.Tanh(next);
            }
            else if (name == Gru)
            {
                double reset = Sigmoid(first), update = Sigmoid(Pair(1));
                double candidate = Math.Tanh(Dot(r, c + 2 * H, 0) + reset * Dot(r, c + 2 * H, 1));
                y = candidate + update * (Value(1, r * H + c) - candidate);
            }
            else y = name == Relu ? Math.Max(0, first) : Math.Tanh(first);
            Compare(actual[0], r, c, y);
        }
    }

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var f = new Frame();
        var torch = f.Import("torch");
        var aten = f.Attr(f.Attr(torch, "ops"), "aten");
        var compiler = new FxCompiler(f, torch);
        var codec = new Tensors(f, torch);
        var get = f.Attr(f.Import("operator"), "getitem");
        var pack = f.Attr(f.Attr(aten, Pack), "default");
        int count = 0;
        foreach (var name in new[] { Relu, Tanh, Gru, Lstm })
        {
            bool lstm = name == Lstm, composed = false;
            var (referenceProgram, inputs) = Example(name);
            var op = f.Attr(f.Attr(aten, name), "default");
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);

            nint Evaluate(nint[] values, bool symbolic)
            {
                nint Invoke(nint target, params nint[] args) => symbolic
                    ? f.Invoke(graph, "call_function", target, f.Tuple(args)) : f.Call(target, args);
                nint Real(double number) => f.Own(Api.PyFloat_FromDouble(number));
                int b = lstm ? 3 : 2;
                nint PackWeight(int slot) => symbolic ? Invoke(pack, values[slot])
                    : HalfWeightOracle.PackReference(f, pack, values[slot]);
                nint input = PackWeight(b), hidden = PackWeight(b + 1);
                if (input == 0 || hidden == 0)
                {
                    if (symbolic || input != hidden) throw new InvalidDataException("Inconsistent native packing availability.");
                    composed = true;
                    // The initial values span all 255 activation levels. Ask
                    // PyTorch to choose the scale and run its dense cell using
                    // the actual dequantized projections of those same weights.
                    nint Activation(int i)
                    {
                        var q = f.Invoke(aten, "quantize_per_tensor_dynamic", values[i],
                            f.Attr(torch, "quint8"), f.Boolean(false));
                        return f.Invoke(q, "dequantize");
                    }
                    nint Weight(int i, int zero, double scale)
                    {
                        var w = f.Invoke(f.Invoke(values[i], "float"), "sub", f.Integer(zero));
                        return f.Invoke(w, "mul", Real(scale));
                    }
                    nint recurrent = Activation(1);
                    return f.Invoke(aten, name["quantized_".Length..], Activation(0),
                        lstm ? f.Tuple([recurrent, values[2]]) : recurrent,
                        Weight(b, InputZero, InputScale), Weight(b + 1, RecurrentZero, RecurrentScale),
                        values[b + 2], values[b + 3]);
                }
                nint state = lstm ? f.Tuple([values[1], values[2]]) : values[1];
                return Invoke(op, values[0], state, values[b], values[b + 1], values[b + 2], values[b + 3],
                    input, hidden, values[b + 4], values[b + 5], Real(InputScale), Real(RecurrentScale),
                    f.Integer(InputZero), f.Integer(RecurrentZero));
            }

            var symbols = inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String("x" + i))).ToArray();
            nint result = Evaluate(symbols, true);
            nint Slot(int index) => f.Invoke(graph, "call_function", get, f.Tuple([result, f.Integer(index)]));
            f.Invoke(graph, "output", lstm ? f.Tuple([Slot(0), Slot(1)]) : f.Tuple([result]));
            var program = compiler.Read(f, count, module).Region;
            if (program.Steps.Count != referenceProgram.Steps.Count ||
                !program.Outputs.SequenceEqual(referenceProgram.Outputs))
                throw new InvalidDataException("Missing cell operand or reordered result.");
            var native = Evaluate([.. inputs.Select(codec.Write)], false);
            var actual = executor.Execute(program, inputs, default);
            int budget = Budget;
            if (actual.Count != (lstm ? 2 : 1)) throw new InvalidDataException("Incomplete recurrent output.");
            for (int i = 0; i < actual.Count; ++i)
            {
                var expected = codec.Read(lstm ? f.Item(native, i) : native, ref budget);
                if (expected.Type != FxElementType.Float32 || expected.Shape is not [M, H]) throw new InvalidDataException();
                var values = MemoryMarshal.Cast<byte, float>(expected.Data);
                for (int j = 0; j < values.Length; ++j) Compare(actual[i], j / H, j % H, values[j]);
            }
            Console.Error.WriteLine($"PASS {name} via " +
                (composed ? "PyTorch dynamic activation quantization and dense cell" : "native FBGEMM"));
            ++count;
        }
    }
}

