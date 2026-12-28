using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ClassificationOracle
{
    internal const int Count = 40;
    internal const int GradientCalls = 12;

    internal static bool Includes(LibrarySchema schema) => !schema.WritesState &&
        AtenOperations.Kind(schema) is OperationKind.SoftmaxCrossEntropyLoss or
            OperationKind.NegativeLogLikelihoodLoss or OperationKind.NegativeLogLikelihoodGradient;

    internal static void RejectUnsafe()
    {
        var schema = AtenOperations.Resolve("cross_entropy_loss", "")!;
        var cases = Samples(schema, false).ToArray();
        foreach (var sample in cases.Where(s => s.Weighted || s.Reduction != 1))
            Reject(() => FxGradients.Forward(sample.Region(schema)));
        var mean = cases[0];
        var region = mean.Region(schema);
        foreach (long invalid in new long[] { long.MinValue, -1, 3, long.MaxValue })
        {
            long[] targets = [0, invalid, 1, 2];
            var bad = mean.Inputs[1] with { Data = MemoryMarshal.AsBytes(targets.AsSpan()).ToArray() };
            Reject(() => FxBinding.ForExecution(region, [mean.Inputs[0], bad], 4096, false, default));
        }
        var input = mean.Inputs[0] with { Shape = [2, 3, 2] };
        var labels = mean.Inputs[1] with { Shape = [2, 2] };
        var bound = FxBinding.ForExecution(FxGradients.Forward(region), [input, labels], 4096, true, default);
        Reject(() => FxGradients.CheckBackwardBudget(region, bound));
        Reject(() => FxGradients.Backward(region, [input, labels, mean.Expected[0]], [mean.Expected[0]]));
        Reject(() => FxGradients.Backward(region, [mean.Inputs[0], mean.Inputs[0], mean.Expected[0]], [mean.Expected[0]]));

        static void Reject(Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("Unsafe classification or derivative accepted.");
        }
    }

    private sealed record Case(FxTensor[] Inputs, FxTensor[] Expected, int Reduction, bool Weighted,
        bool Functional = false)
    {
        internal FxRegion Region(LibrarySchema schema)
        {
            int n = Inputs.Length;
            var call = new FxAtenCall(schema.Name, schema.Overload, [.. Enumerable.Range(0, n)],
                new(new AtenInteger("reduction", Reduction), new AtenInteger("ignore_index", -100)));
            return new(0, n, [.. Enumerable.Range(0, Expected.Length)
                .Select(i => new FxStep(FxOp.Aten, 0, Call: call with { Output = i }))],
                [.. Enumerable.Range(n, Expected.Length)]);
        }
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var executor = new FxRegionExecutor(runtime, default, 1 << 20);
        foreach (var sample in Samples(schema, false))
        {
            var region = sample.Region(schema);
            Validate(region, sample, schema);
            var output = executor.Execute(region, sample.Inputs, default);
            if (output.Count != sample.Expected.Length) throw new InvalidDataException("Missing loss projection.");
            for (int i = 0; i < output.Count; ++i) _ = Difference(sample.Expected[i], output[i]);
        }
    }

    private static void Validate(FxRegion region, Case sample, LibrarySchema schema)
    {
        var binding = FxBinding.ForExecution(region, sample.Inputs, 1 << 20, false, default);
        if (binding.Program.Steps.Length != sample.Expected.Length ||
            binding.Program.Steps.Any(step => !ReferenceEquals(step.Contract?.Schema, schema)))
            throw new InvalidDataException("Classification changed its source contract.");
    }

    internal static void Run(string runtime, string model) => Compare(runtime, model, false);
    internal static void Gradients(string runtime, string model) => Compare(runtime, model, true);

    private static void Compare(string runtime, string model, bool gradients)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var functional = scope.Attr(scope.Attr(torch, "nn"), "functional");
        var compiler = new FxCompiler(scope, torch);
        if (gradients) scope.Invoke(torch, "set_grad_enabled", scope.Boolean(true));
        int calls = 0, values = 0;
        float maxError = 0;
        var names = new HashSet<string>();
        foreach (var schema in LibrarySchemas.Standard.EnumerateSignatures().Where(Includes))
        foreach (var sample in Samples(schema, gradients))
        {
            using var f = new Frame();
            Console.Error.WriteLine($"Checking {schema.Name} reduction={sample.Reduction}, " +
                $"weighted={sample.Weighted}, functional={sample.Functional}.");
            names.Add(schema.Name);
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var target = sample.Functional
                ? f.Attr(functional, schema.Name == "cross_entropy_loss" ? "cross_entropy" : "nll_loss")
                : f.Attr(f.Attr(aten, schema.Name), "default");
            var nodes = sample.Inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            var tensors = sample.Inputs.Select(codec.Write).ToArray();
            if (gradients) f.Invoke(tensors[0], "requires_grad_", f.Boolean(true));
            var node = Invoke(nodes, true);
            bool pair = sample.Expected.Length == 2;
            nint Port(int index) => f.Invoke(graph, "call_function", f.Attr(f.Import("operator"), "getitem"),
                f.Tuple([node, f.Integer(index)]));
            f.Invoke(graph, "output", pair ? f.Tuple([Port(0), Port(1)]) : node);
            var plan = compiler.Read(f, calls, module);
            if (plan.TupleResult != pair || !plan.TensorArguments.SequenceEqual(Enumerable.Range(0, nodes.Length)))
                throw new InvalidDataException("Classification changed its arguments or projections.");
            Validate(plan.Region, sample, schema);
            var region = gradients ? FxGradients.Forward(plan.Region) : plan.Region;
            if (gradients) FxGradients.CheckBackwardBudget(plan.Region,
                FxBinding.ForExecution(region, sample.Inputs, 1 << 20, true, default));
            int budget = 8192;
            var native = Invoke(tensors, false);
            var actual = executor.Execute(region, sample.Inputs, default);
            ++calls;
            if (actual.Count != sample.Expected.Length) throw new InvalidDataException("Missing classification result.");
            for (int i = 0; i < actual.Count; ++i)
            {
                var reference = codec.Read(f.Invoke(pair ? f.Item(native, i) : native, "contiguous"), ref budget);
                _ = Difference(sample.Expected[i], reference);
                maxError = Math.Max(maxError, Difference(reference, actual[i]));
                values += reference.Data.Length / sizeof(float);
            }
            if (!gradients) continue;

            var cotangent = f.Invoke(f.Invoke(torch, "ones_like", native), "mul", f.Integer(2));
            var refs = f.Invoke(f.Attr(torch, "autograd"), "grad", native, f.Tuple([tensors[0]]), cotangent);
            var reverse = FxGradients.Backward(plan.Region, [.. sample.Inputs, actual.Single()],
                [codec.Read(cotangent, ref budget)]);
            _ = FxBinding.ForExecution(reverse.Region, reverse.Inputs, 1 << 20, true, default);
            var packed = codec.Gradients(sample.Inputs, executor.Execute(reverse.Region, reverse.Inputs, default));
            if (Frame.Count(packed) != 2 || f.Item(packed, 1) != f.Attr(f.Import("builtins"), "None"))
                throw new InvalidDataException("Integer targets must have a None gradient.");
            var result = codec.Read(f.Item(packed, 0), ref budget);
            var derivative = codec.Read(f.Invoke(f.Item(refs, 0), "contiguous"), ref budget);
            maxError = Math.Max(maxError, Difference(derivative, result));
            values += derivative.Data.Length / sizeof(float);
            ++calls;

            nint Invoke(nint[] args, bool symbolic)
            {
                var kwargs = f.Own(Api.PyDict_New());
                int index = 1;
                foreach (var port in schema.Inputs.Skip(1))
                    Keyword(port.Name, port.Name == "weight" && !sample.Weighted
                        ? f.Attr(f.Import("builtins"), "None") : args[index++]);
                Keyword("ignore_index", f.Integer(-100));
                Keyword("reduction", sample.Functional ? f.String("mean") : f.Integer(sample.Reduction));
                var first = f.Tuple([args[0]]);
                return symbolic ? f.Invoke(graph, "call_function", target, first, kwargs)
                    : f.Own(Api.PyObject_Call(target, first, kwargs));

                void Keyword(string name, nint value)
                {
                    if (Api.PyDict_SetItemString(kwargs, name, value) != 0) throw Frame.Failed();
                }
            }
        }
        if (calls != (gradients ? GradientCalls : Count)) throw new InvalidDataException("Missing classification calls.");
        Console.Error.WriteLine($"PASS {names.Count} ATen classification signatures, {calls} FX/IPC calls, " +
            $"{values} FP32 values vs PyTorch{(gradients ? " autograd" : "")}, max error {maxError:R}.");
    }

    private static float Difference(FxTensor expected, FxTensor actual)
    {
        if (!actual.Shape.SequenceEqual(expected.Shape) || actual.Type != FxElementType.Float32 ||
            expected.Data.Length != actual.Data.Length) throw new InvalidDataException("Classification shape or type.");
        var a = MemoryMarshal.Cast<byte, float>(actual.Data);
        var b = MemoryMarshal.Cast<byte, float>(expected.Data);
        float largest = 0;
        for (int i = 0; i < a.Length; ++i)
        {
            float delta = MathF.Abs(a[i] - b[i]);
            if (!(delta <= 2e-6f + 2e-6f * MathF.Abs(b[i])))
                throw new InvalidDataException($"Classification value {i}: expected {b[i]:R}, found {a[i]:R}.");
            largest = Math.Max(largest, delta);
        }
        return largest;
    }

    private static IEnumerable<Case> Samples(LibrarySchema schema, bool gradients)
    {
        bool image = schema.Name.Contains("2d", StringComparison.Ordinal);
        bool backward = schema.Name.EndsWith("_backward", StringComparison.Ordinal);
        bool pair = schema.Outputs.Length == 2;
        bool logits = schema.Name == "cross_entropy_loss";
        if (gradients && (backward || pair)) yield break;
        foreach (bool weighted in new[] { false, true })
        {
            if (gradients && weighted) continue;
            yield return Create(image, weighted, 1);
            if (backward || pair) continue;
            if (!gradients)
            {
                yield return Create(image, weighted, 0);
                yield return Create(image, weighted, 2);
            }
            if (logits || schema.Name == "nll_loss_nd")
            {
                if (!gradients) yield return Create(true, weighted, 1);
                yield return Create(true, weighted, 1) with { Functional = true };
            }
        }

        Case Create(bool spatial, bool weighted, int mode)
        {
            int[] shape = spatial ? [2, 3, 1, 2] : [4, 3];
            int[] labelsShape = spatial ? [2, 1, 2] : [4];
            float[] scores = [-1, -3, -2, -4, -6, -2, -1, -3, -2, -2, -5, -1];
            long[] targets = [2, -100, 1, 0];
            float[] weights = weighted ? [.5f, 1, 2] : [1, 1, 1];
            float mass = weights.Sum();
            var outputs = new float[4];
            var slope = new float[12];
            for (int i = 0; i < targets.Length; ++i)
            {
                int label = (int)targets[i];
                if (label == -100) continue;
                int Channel(int c) => spatial ? i / 2 * 6 + c * 2 + i % 2 : 3 * i + c;
                double correction = logits ? Math.Log(Enumerable.Range(0, 3).Sum(c => Math.Exp(scores[Channel(c)]))) : 0;
                outputs[i] = (float)(weights[label] * (correction - scores[Channel(label)]));
                slope[Channel(label)] = -2f / mass * weights[label];
            }
            FxTensor[] inputs = [Data(shape, scores), new(FxElementType.Int64, labelsShape,
                MemoryMarshal.AsBytes(targets.AsSpan()).ToArray())];
            if (weighted) inputs = [.. inputs, Data([3], weights)];
            if (backward) return new([Data([], [2]), .. inputs, Data([], [mass])], [Data(shape, slope)], mode, weighted);
            var loss = mode == 0 ? Data(labelsShape, outputs) : Data([], [outputs.Sum() / (mode == 1 ? mass : 1)]);
            return new(inputs, pair ? [loss, Data([], [mass])] : [loss], mode, weighted);
        }

        static FxTensor Data(int[] shape, float[] values) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    }
}
