using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class BlockedLayoutOracle
{
    internal const int Count = 28;
    internal const int PrivateTransposes = 1;
    internal const int Adjoints = 6;
    internal const int Destinations = 12 + Adjoints;

    private sealed record Scenario(FxRegion Region, FxTensor[] Inputs, FxTensor[] Outputs);

    private static Scenario Create(LibrarySchema schema)
    {
        static float[] Data(int n, int phase = 0) =>
            [.. Enumerable.Range(0, n).Select(i => ((i * 13 + phase) % 23 - 11) * .125f)];
        static FxTensor F(int[] dimensions, float[] values) =>
            new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

        string name = schema.Name;
        bool written = schema.WritesState && name != "_mkldnn_transpose_";
        List<FxStep> steps = [];
        FxTensor[] inputs;
        int Step(string op, int[] args, AtenArguments? settings = null, int port = 0, bool write = false)
        {
            steps.Add(new(FxOp.Aten, args[0], Call: new(op, write ? "out" : "", args, settings ?? new()) { Output = port }));
            return inputs.Length + steps.Count - 1;
        }
        int Pack(int slot) => Step("to_mkldnn", [slot]);
        int Dense(int slot) => Step("to_dense", [slot]);
        Scenario Finish(int[] ports, params FxTensor[] values) => new(new(0, inputs.Length, steps, ports), inputs, values);
        Scenario Single(int[] slots, FxTensor result, AtenArguments? settings = null)
        {
            int[] ports = written ? [.. slots, Pack(0)] : slots;
            int value = Step(name, ports, settings, write: written);
            return Finish([name == "to_mkldnn_backward" ? value : Dense(value)], result);
        }

        if (name is "mkldnn_linear" or "mkldnn_linear_backward_input" or "mkldnn_linear_backward" or "mkldnn_linear_backward_weights")
        {
            var a = Data(6);
            var b = Data(9, 3);
            var c = Data(3, 5);
            var dy = Data(6, 8);
            float[] y = new float[6], dx = new float[6], dw = new float[9], db = new float[3];
            for (int i = 0; i < 2; ++i)
                for (int j = 0; j < 3; ++j)
                {
                    y[3 * i + j] = c[j];
                    db[j] += dy[3 * i + j];
                    for (int k = 0; k < 3; ++k)
                    {
                        y[3 * i + j] += a[3 * i + k] * b[3 * j + k];
                        dx[3 * i + k] += dy[3 * i + j] * b[3 * j + k];
                        dw[3 * j + k] += dy[3 * i + j] * a[3 * i + k];
                    }
                }
            if (name == "mkldnn_linear")
            {
                inputs = [F([2, 3], a), F([3, 3], b), F([3], c)];
                return Single([Pack(0), 1, 2], F([2, 3], y));
            }
            if (name == "mkldnn_linear_backward_input")
            {
                inputs = [F([2, 3], dy), F([3, 3], b)];
                return Single([Pack(0), 1], F([2, 3], dx), new(new AtenIntegers("input_size", [2, 3])));
            }
            inputs = [F([2, 3], a), F([2, 3], dy), F([3, 3], b)];
            int x = Pack(0), gradient = Pack(1);
            if (written)
            {
                bool full = name == "mkldnn_linear_backward";
                int inputDestination = full ? Pack(0) : -1;
                int weightDestination = Step("clone", [2]);
                int biasDestination = Step("new_zeros", [2], new(new AtenIntegers("size", [3])));
                int[] ports = full ? [x, gradient, 2, inputDestination, weightDestination, biasDestination]
                    : [gradient, x, 2, weightDestination, biasDestination];
                var args = full ? new AtenArguments(new AtenIntegers("output_mask", [1, 1, 1]))
                    : new AtenArguments(new AtenFlag("bias_defined", true));
                int inputGradient = full ? Step(name, ports, args, write: true) : -1;
                int weightGradient = Step(name, ports, args, full ? 1 : 0, true);
                int biasGradient = Step(name, ports, args, full ? 2 : 1, true);
                int[] outputs = full ? [Dense(inputGradient), Step("clone", [weightGradient]), Step("clone", [biasGradient])]
                    : [Step("clone", [weightGradient]), Step("clone", [biasGradient])];
                return full ? Finish(outputs, F([2, 3], dx), F([3, 3], dw), F([3], db))
                    : Finish(outputs, F([3, 3], dw), F([3], db));
            }
            if (name == "mkldnn_linear_backward")
            {
                int[] operands = [x, gradient, 2];
                var mask = new AtenArguments(new AtenIntegers("output_mask", [1, 1, 1]));
                int first = Step(name, operands, mask);
                int second = Step(name, operands, mask, 1);
                int third = Step(name, operands, mask, 2);
                return Finish([Dense(first), second, third], F([2, 3], dx), F([3, 3], dw), F([3], db));
            }
            int[] pair = [gradient, x, 2];
            var bias = new AtenArguments(new AtenFlag("bias_defined", true));
            return Finish([Step(name, pair, bias), Step(name, pair, bias, 1)], F([3, 3], dw), F([3], db));
        }

        if (name is "mkldnn_reorder_conv2d_weight" or "mkldnn_reorder_conv3d_weight")
        {
            bool image = name == "mkldnn_reorder_conv2d_weight";
            inputs = [image ? F([4, 3, 3, 3], Data(108)) : F([4, 3, 3, 3, 3], Data(324))];
            return Single([Pack(0)], inputs[0]);
        }

        var plane = Data(16);
        if (name == "mkldnn_convolution")
        {
            float[] w = Data(9, 1), result = new float[16];
            inputs = [F([1, 1, 4, 4], plane), F([1, 1, 3, 3], w), F([1], [.25f])];
            for (int i = 0; i < 16; ++i)
            {
                result[i] = .25f;
                for (int j = 0; j < 9; ++j)
                {
                    int r = i / 4 + j / 3 - 1, c = i % 4 + j % 3 - 1;
                    if ((uint)r < 4 && (uint)c < 4) result[i] += plane[4 * r + c] * w[j];
                }
            }
            return Single([Pack(0), 1, 2], F([1, 1, 4, 4], result), new(new AtenIntegers("padding", [1, 1]),
                new AtenIntegers("stride", [1, 1]), new AtenIntegers("dilation", [1, 1]), new AtenInteger("groups", 1)));
        }
        if (name == "mkldnn_adaptive_avg_pool2d_backward")
        {
            var dy = Data(4, 5);
            inputs = [F([1, 1, 4, 4], plane), F([1, 1, 2, 2], dy)];
            float[] dx = [.. Enumerable.Range(0, 16).Select(i => dy[(i / 8) * 2 + i % 4 / 2] / 4)];
            return Single([Pack(1), Pack(0)], F([1, 1, 4, 4], dx));
        }
        if (name == "mkldnn_adaptive_avg_pool2d")
        {
            inputs = [F([1, 1, 4, 4], plane)];
            int size = written ? 4 : 2;
            float[] y = new float[size * size];
            for (int i = 0; i < 16; ++i)
                y[(i / 4 * size / 4) * size + (i % 4 * size / 4)] += plane[i] * size * size / 16;
            return Single([Pack(0)], F([1, 1, size, size], y), new(new AtenIntegers("output_size", [size, size])));
        }
        if (name is "mkldnn_max_pool2d_backward" or "mkldnn_max_pool3d_backward")
        {
            int d = name == "mkldnn_max_pool3d_backward" ? 3 : 2;
            int[] dimensions = d == 2 ? [1, 1, 4, 4] : [1, 1, 3, 4, 4];
            int volume = d == 2 ? 16 : 48;
            float[] values = [.. Enumerable.Range(0, volume).Select(i => ((i * 13) % 53 - 26) * .125f)];
            float[] upstream = Data(volume, 6), derivative = new float[volume];
            inputs = [F(dimensions, values), F(dimensions, upstream)];
            for (int i = 0; i < volume; ++i)
            {
                int winner = i;
                for (int j = 0; j < volume; ++j)
                    if (Math.Abs(j / 16 - i / 16) <= 1 && Math.Abs(j / 4 % 4 - i / 4 % 4) <= 1 &&
                        Math.Abs(j % 4 - i % 4) <= 1 && values[j] > values[winner])
                        winner = j;
                derivative[winner] += upstream[i];
            }
            AtenIntegers Axis(string key, long val) => new(key, [.. Enumerable.Repeat(val, d)]);
            var windows = new AtenArguments(Axis("kernel_size", 3), Axis("stride", 1),
                Axis("padding", 1), Axis("dilation", 1), new AtenFlag("ceil_mode", false));
            int source = Pack(0), delta = Pack(1);
            int output = Step(name[..^"_backward".Length], [source], windows);
            return Single([delta, output, source], F(dimensions, derivative), windows);
        }
        if (name is "mkldnn_max_pool2d" or "mkldnn_max_pool3d")
        {
            int d = name == "mkldnn_max_pool3d" ? 3 : 2;
            int[] dims = d == 2 ? [1, 1, 4, 4] : [1, 1, 3, 4, 4];
            var data = Data(d == 2 ? 16 : 48);
            inputs = [F(dims, data)];
            float[] maxima = new float[data.Length];
            for (int i = 0; i < data.Length; ++i)
            {
                float best = float.NegativeInfinity;
                for (int j = 0; j < data.Length; ++j)
                    if (Math.Abs(j / 16 - i / 16) <= 1 && Math.Abs(j / 4 % 4 - i / 4 % 4) <= 1 &&
                        Math.Abs(j % 4 - i % 4) <= 1) best = Math.Max(best, data[j]);
                maxima[i] = best;
            }
            AtenIntegers Axis(string key, long val) => new(key, [.. Enumerable.Repeat(val, d)]);
            return Single([Pack(0)], F(dims, maxima), new(Axis("kernel_size", 3), Axis("stride", 1),
                Axis("padding", 1), Axis("dilation", 1), new AtenFlag("ceil_mode", false)));
        }

        inputs = [F([4, 4], plane)];
        int width = written ? 4 : 8;
        return name switch
        {
            "to_mkldnn" => Single([0], inputs[0]),
            "to_mkldnn_backward" => Single([Pack(0), 0], inputs[0]),
            "_mkldnn_reshape" => Single([Pack(0)], F([16 / width, width], plane),
                new(new AtenIntegers("shape", [16 / width, width]))),
            "_mkldnn_transpose" or "_mkldnn_transpose_" => Single([Pack(0)],
                F([4, 4], [.. Enumerable.Range(0, 16).Select(i => plane[i % 4 * 4 + i / 4])]),
                new(new AtenInteger("dim0", 0), new AtenInteger("dim1", 1))),
            _ => throw new InvalidDataException("Unknown blocked tensor contract.")
        };
    }

    private static void Compare(FxTensor[] actual, FxTensor[] expected)
    {
        if (actual.Length != expected.Length) throw new InvalidDataException("Incorrect result count.");
        for (int i = 0; i < actual.Length; ++i)
            if (actual[i].Type != FxElementType.Float32 || !actual[i].Shape.AsSpan().SequenceEqual(expected[i].Shape) ||
                !actual[i].Data.AsSpan().SequenceEqual(expected[i].Data))
                throw new InvalidDataException($"Blocked layout output {i} differs from its exact dyadic reference.");
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var test = Create(schema);
        var binding = FxBinding.ForExecution(test.Region, test.Inputs, 1 << 20, false, default);
        if (binding.Program.Steps.All(s => s.Contract?.Schema?.Name != schema.Name || s.Contract?.Schema?.Overload != schema.Overload))
            throw new InvalidDataException("Lost blocked layout overload.");
        var result = new FxRegionExecutor(runtime, default, 1 << 20).Execute(test.Region, test.Inputs, default);
        Compare([.. result], test.Outputs);
        if (schema.Name != "_mkldnn_transpose_") return;
        // The freshly packed input must not also escape or have an additional reader.
        var escaped = test.Region with { Outputs = [.. test.Region.Outputs, test.Region.InputCount] };
        try { _ = FxBinding.ForExecution(escaped, test.Inputs, 1 << 20, false, default); }
        catch (NotSupportedException) { return; }
        throw new InvalidDataException("A transposed private alias escaped.");
    }
}

