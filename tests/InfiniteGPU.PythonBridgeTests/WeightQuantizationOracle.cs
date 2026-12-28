using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static class WeightQuantizationOracle
{
    private const int Rows = 3;

    private static FxTensor Weights(int width, int variant = 0)
    {
        float[] x = [.. Enumerable.Range(0, Rows * width).Select(i =>
            variant switch
            {
                1 => .23f + .021f * (i % 80),
                2 => -1e-7f * (i % 97),
                3 => 0,
                4 => MathF.Sin(.22f * i) * 7.3f - .3f,
                _ => ((i * 193) % 507 - 253) / 16f
            })];
        if (variant == 0) (x[0], x[^1]) = (-128f / 8, 127f / 8);
        return new(FxElementType.Float32, [Rows, width], MemoryMarshal.AsBytes(x.AsSpan()).ToArray());
    }

    private static FxRegion Sequence()
    {
        var step = new FxStep(FxOp.Aten, 0, Call: new(AtenOperations.WeightQuantization, "", [0], new()));
        return new(0, 1, step.TupleResults()!, [1, 2]);
    }

    internal static void Exercise(IRegionExecutor runtime)
    {
        var executor = new FxRegionExecutor(runtime, default, 1 << 20);
        var region = Sequence();
        foreach (int width in new[] { 1, 15, 16, 31, 32, 63, 64, 67, 521 })
        {
            var weights = Weights(width);
            var results = executor.Execute(region, [weights], default);
            if (results is not [{ Type: FxElementType.QInt8, Shape: [Rows, var columns] } codes,
                { Type: FxElementType.Int32, Shape: [Rows] } sums] || columns != width) throw Invalid();
            var metadata = AffineParameters.Read(codes.Data, true);
            if (metadata.Scale != .125 || metadata.ZeroPoint != 0) throw Invalid();
            var q = MemoryMarshal.Cast<byte, sbyte>(codes.Data.AsSpan(AffineParameters.PrefixBytes));
            var x = MemoryMarshal.Cast<byte, float>(weights.Data);
            var offsets = MemoryMarshal.Cast<byte, int>(sums.Data);
            for (int row = 0; row < Rows; ++row)
            {
                int sum = 0;
                for (int n = row * width; n < (row + 1) * width; ++n)
                {
                    if (q[n] != (int)Math.Round(x[n] * 8)) throw Invalid();
                    sum += q[n];
                }
                if (offsets[row] != sum) throw Invalid();
            }
        }
        try
        {
            _ = FxBinding.ForExecution(region with { Steps = [region.Steps[1]], Outputs = [1] },
                [Weights(32)], 1 << 20, false, default);
        }
        catch (NotSupportedException) { return; }
        throw Invalid();
    }

    internal static void Compare(nint torch, nint aten, List<string> failures)
    {
        var executor = new FxRegionExecutor(new RegionRuntime([OrtRegionBackend.Cpu(1)]), default, 1 << 20);
        int direct = 0, composed = 0;
        for (int variant = 0; variant < 5; ++variant)
        {
            try
            {
                using var f = new Frame();
                var codec = new Tensors(f, torch);
                var input = Weights(67, variant);
                var call = f.Attr(f.Attr(aten, AtenOperations.WeightQuantization), "default");
                var matrix = codec.Write(input);
                // This helper recognizes only the pinned build's explicit
                // "not built with FBGEMM operators" RuntimeError.
                var reference = HalfWeightOracle.PackReference(f, call, matrix);
                if (reference == 0)
                {
                    reference = CpuReference(f, torch, matrix, variant);
                    ++composed;
                }
                else ++direct;
                var actual = codec.WriteWeights(executor.Execute(Sequence(), [input], default));
                for (int i = 0; i < 2; ++i)
                    if (Frame.Int64(f.Invoke(torch, "equal", f.Item(reference, i), f.Item(actual, i))) != 1)
                        throw Invalid();
                if (Api.PyFloat_AsDouble(f.Item(reference, 2)) != Api.PyFloat_AsDouble(f.Item(actual, 2)) ||
                    Frame.Int64(f.Item(reference, 3)) != Frame.Int64(f.Item(actual, 3))) throw Invalid();

                var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
                var module = f.Invoke(f.Import("types"), "SimpleNamespace");
                Frame.Set(module, "graph", graph);
                var value = f.Invoke(graph, "placeholder", f.String("weight"));
                var packed = f.Invoke(graph, "call_function", call, f.Tuple([value]));
                var get = f.Attr(f.Import("operator"), "getitem");
                nint Pick(int port) => f.Invoke(graph, "call_function", get, f.Tuple([packed, f.Integer(port)]));
                f.Invoke(graph, "output", f.Tuple([Pick(1), Pick(0)]));
                var plan = new FxCompiler(f, torch).Read(f, variant, module);
                var projected = executor.Execute(plan.Region, [input], default);
                for (int i = 0; i < 2; ++i)
                    if (Frame.Int64(f.Invoke(torch, "equal", f.Item(reference, 1 - i),
                        codec.Write(projected[i]))) != 1) throw Invalid();
            }
            catch (Exception error) when (SignatureEvidence.MayContinue(error))
            {
                failures.Add($"{AtenOperations.WeightQuantization} case {variant} ({error.GetType().Name})");
            }
        }
        Console.Error.WriteLine($"Weight quantization references: {direct} FBGEMM, {composed} composed PyTorch CPU.");
    }

    private static nint CpuReference(Frame f, nint torch, nint matrix, int variant)
    {
        // Independent, closed-form affine parameters for the five fixtures.
        // For the trigonometric sample only the extrema depend on libm.
        // Do not call the runtime range finder or read its output metadata.
        double high = Api.PyFloat_AsDouble(f.Invoke(f.Invoke(matrix, "max"), "item"));
        double low = Api.PyFloat_AsDouble(f.Invoke(f.Invoke(matrix, "min"), "item"));
        (float scale, int zero) = variant switch
        {
            0 => (.125f, 0),
            1 => ((float)(high / 255), -128),
            2 => (6.1e-5f, 127),
            // Degenerate range. The closer signed endpoint is +127.
            3 => (.1f, 127),
            4 => ((float)((high - low) / 255), 5),
            _ => throw Invalid()
        };
        var q = f.Invoke(torch, "quantize_per_tensor", matrix, f.Own(Api.PyFloat_FromDouble(scale)),
            f.Integer(zero), f.Attr(torch, "qint8"));
        var storage = f.Invoke(q, "int_repr");
        var centered = f.Invoke(f.Invoke(storage, "to", f.Attr(torch, "int32")), "sub", f.Integer(zero));
        var offsets = f.Invoke(f.Invoke(centered, "sum", f.Integer(1)), "to", f.Attr(torch, "int32"));
        return f.Tuple([storage, offsets, f.Invoke(q, "q_scale"), f.Invoke(q, "q_zero_point")]);
    }

    private static InvalidDataException Invalid() => new("Mismatched signed weight quantization.");
}
