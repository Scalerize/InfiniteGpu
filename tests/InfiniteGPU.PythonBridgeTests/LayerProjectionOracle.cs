using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class LayerProjectionOracle
{
    internal const int Count = 15;
    internal const int GradientCalls = 60;
    internal const string Name = "native_layer_norm";
    internal const string Backward = "native_layer_norm_backward";

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        if (schema.Name == Backward)
        {
            CheckBackward(runtime, schema);
            return;
        }
        FxAtenCall call = new(Name, "", [0, 1, 2],
            new(new AtenIntegers("normalized_shape", [2]), new AtenNumber("eps", 3)));
        FxRegion region = new(0, 3, [new(FxOp.Aten, 0, Call: call),
            new(FxOp.Aten, 0, Call: call with { Output = 1 }),
            new(FxOp.Aten, 0, Call: call with { Output = 2 })], [3, 4, 5]);
        FxTensor[] inputs = [Data([1, 2], [1, -1]), Data([2], [2, -1]), Data([2], [1, 1])];
        var binding = FxBinding.ForExecution(region, inputs, 4096, false, default);
        if (!binding.Program.SharesNormalization(1) || !binding.Program.SharesNormalization(2) ||
            binding.Program.Steps.Any(s => !ReferenceEquals(s.Contract?.Schema, schema)))
            throw new InvalidDataException("A layer normalization projection lost its source identity.");
        var result = new FxRegionExecutor(runtime, default, 4096).Execute(region, inputs, default);
        if (result.Count != 3 || !result[0].Data.SequenceEqual(Data([2], [2, 1.5f]).Data) ||
            !result[1].Data.SequenceEqual(BitConverter.GetBytes(0f)) ||
            !result[2].Data.SequenceEqual(BitConverter.GetBytes(.5f)))
            throw new InvalidDataException("Incorrect layer normalization statistics.");
    }

    private static void CheckBackward(IRegionExecutor runtime, LibrarySchema schema)
    {
        FxAtenCall call = new(Backward, "", [0, 1, 2, 3, 4, 5],
            new(new AtenIntegers("normalized_shape", [2]), new AtenIntegers("output_mask", [1, 1, 1])));
        var tuple = new FxStep(FxOp.Aten, 0, Call: call).TupleResults() ??
            throw new InvalidDataException("A backward operation must return three projections.");
        FxRegion region = new(0, 6, tuple, [6, 7, 8]);
        FxTensor[] inputs = [Data([1, 2], [1, 2]), Data([1, 2], [3, 1]), Data([1, 1], [2]),
            Data([1, 1], [.5f]), Data([2], [2, -1]), Data([2], [1, 1])];
        var binding = FxBinding.ForExecution(region, inputs, 4096, false, default);
        if (!binding.Program.SharesNormalization(1) || !binding.Program.SharesNormalization(2) ||
            binding.Program.Steps.Any(s => !ReferenceEquals(s.Contract?.Schema, schema)))
            throw new InvalidDataException("A layer normalization derivative lost its source identity.");
        var result = new FxRegionExecutor(runtime, default, 4096).Execute(region, inputs, default);
        if (result.Count != 3 || !result[0].Data.SequenceEqual(Data([2], [.75f, -.75f]).Data) ||
            !result[1].Data.SequenceEqual(Data([2], [.5f, -1]).Data) ||
            !result[2].Data.SequenceEqual(Data([2], [1, 2]).Data))
            throw new InvalidDataException("Incorrect layer normalization derivatives.");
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
        float error = 0;
        int[] dimensions = [2, 3, 4];
        foreach (int start in new[] { 0, 1, 2 })
        foreach (int affine in new[] { 0, 1, 2 })
        foreach (int mode in new[] { 0, 1, 2 })
        {
            bool bias = affine == 2;
            bool reverse = mode != 0;
            if (reverse && !bias) continue;
            string operation = reverse ? Backward : Name;
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            int[] trailing = dimensions[start..];
            List<FxTensor> inputs = [Values(dimensions, 1)];
            if (affine > 0) inputs.Add(Values(trailing, 2));
            if (bias) inputs.Add(Values(trailing, 3));
            var epsilon = f.Invoke(f.Import("builtins"), "float", f.String("0.125"));
            var shape = f.Tuple([.. trailing.Select(d => f.Integer(d))]);
            if (reverse)
            {
                var forward = f.Attr(f.Attr(aten, Name), "default");
                var stats = f.Call(forward, codec.Write(inputs[0]), shape, codec.Write(inputs[1]), codec.Write(inputs[2]), epsilon);
                int limit = 1 << 20;
                var mean = codec.Read(f.Item(stats, 1), ref limit);
                var inverse = codec.Read(f.Item(stats, 2), ref limit);
                if (mode == 2)
                {
                    // Explicit, different statistics catch an accidental recomputation.
                    mean = Values(mean.Shape, 4);
                    inverse = Data(inverse.Shape, Enumerable.Repeat(.5f, inverse.Data.Length / 4).ToArray());
                }
                inputs = [Values(dimensions, 5), inputs[0], mean, inverse, inputs[1], inputs[2]];
            }
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var nodes = inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            var target = f.Attr(f.Attr(aten, operation), "default");
            var kwargs = f.Own(Api.PyDict_New());
            nint none = f.Attr(f.Import("builtins"), "None");
            nint Args(nint[] a) => reverse
                ? f.Tuple([a[0], a[1], shape, a[2], a[3], a[4], a[5], f.Tuple([f.Boolean(true), f.Boolean(true), f.Boolean(true)])])
                : f.Tuple([a[0], shape, affine > 0 ? a[1] : none, bias ? a[2] : none, epsilon]);
            var node = f.Invoke(graph, "call_function", target, Args(nodes), kwargs);
            var get = f.Attr(f.Import("operator"), "getitem");
            nint Port(int index) => f.Invoke(graph, "call_function", get, f.Tuple([node, f.Integer(index)]));
            f.Invoke(graph, "output", f.Tuple([Port(0), Port(1), Port(-1)]));
            var plan = compiler.Read(f, calls, module);
            var bound = FxBinding.ForExecution(plan.Region, inputs, 1 << 20, false, default);
            if (!plan.TupleResult || !bound.Program.SharesNormalization(1) || !bound.Program.SharesNormalization(2) ||
                bound.Program.Steps.Any(s => s.Contract?.Schema?.Name != operation))
                throw new InvalidDataException("Incorrect FX layer normalization projection.");
            var native = f.Own(Api.PyObject_Call(target, Args([.. inputs.Select(codec.Write)]), kwargs));
            var actual = executor.Execute(plan.Region, inputs, default);
            if (actual.Count != 3 || Frame.Count(native) != 3) throw new InvalidDataException("Missing normalization output.");
            int budget = 1 << 20;
            for (int port = 0; port < 3; ++port)
            {
                var expected = codec.Read(f.Invoke(f.Item(native, port), "contiguous"), ref budget);
                if (expected.Type != actual[port].Type || !expected.Shape.SequenceEqual(actual[port].Shape))
                    throw new InvalidDataException("Incorrect normalization projection shape.");
                var reference = MemoryMarshal.Cast<byte, float>(expected.Data);
                var result = MemoryMarshal.Cast<byte, float>(actual[port].Data);
                for (int i = 0; i < reference.Length; i++)
                {
                    error = Math.Max(error, Math.Abs(reference[i] - result[i]));
                    if (!(error <= 8e-6f))
                        throw new InvalidDataException($"Layer case {calls}, output {port}, element {i}: " +
                            $"expected {reference[i]:R}, received {result[i]:R}.");
                }
                values += result.Length;
            }
            ++calls;
        }
        if (calls != Count) throw new InvalidDataException("Missing layer projection case.");
        Console.Error.WriteLine($"PASS {calls} FX/IPC layer normalization triples, {values} normalized, statistic and gradient values, " +
            $"maximum error {error:R} against PyTorch.");
    }

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "normalization derivatives", GradientCalls,
            schema => !schema.WritesState && schema.Overload == "" && schema.Name is "layer_norm" or "rms_norm",
            Cases, gradients: true, varySeed: true);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        int[] dims = [2, 2, 2];
        float[] x = [1, -1, 1, -1, -1, 1, 1, -1];
        float[] scale = [1, 2, -1, .5f, .5f, -1, 2, 1];
        float[] offset = [.25f, -.5f, .5f, 1, -1, .25f, -.5f, -1];
        foreach (int start in new[] { 0, 1, 2 })
        foreach (int affine in new[] { 0, 1, 2 })
        {
            bool bias = affine == 2;
            if (schema.Name == "rms_norm" && bias) continue;
            int[] trailing = dims[start..];
            int width = 8 >> start;
            List<FxTensor> inputs = [Data(dims, x)];
            if (affine > 0) inputs.Add(Data(trailing, scale[..width]));
            if (bias) inputs.Add(Data(trailing, offset[..width]));
            var args = new AtenArguments(new AtenIntegers("normalized_shape", [.. trailing.Select(d => (long)d)]),
                new AtenNumber("eps", 3));
            float[] expected = [.. x.Select((v, i) => v * (affine > 0 ? scale[i % width] : 1f) * .5f +
                (bias ? offset[i % width] : 0))];
            var sample = new TensorCase([.. inputs], args, expected);
            yield return sample;
            yield return sample with { Functional = true };
        }
    }

    private static FxTensor Values(int[] shape, int seed) => Data(shape,
        [.. Enumerable.Range(0, shape.Aggregate(1, (a, b) => a * b)).Select(i => ((i * seed + 3) % 7 - 3) * .5f)]);

    private static FxTensor Data(int[] shape, float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
}
