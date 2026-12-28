using System.Runtime.InteropServices;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ChannelOracle
{
    internal const int Count = 8;

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var functional = scope.Attr(scope.Attr(torch, "nn"), "functional");
        var builtins = scope.Import("builtins");
        var compiler = new FxCompiler(scope, torch);
        int calls = 0, compared = 0, refusals = 0;
        double error = 0;
        foreach (bool exact in new[] { false, true })
        {
            foreach (int groups in new[] { 0, 1, 2, 4 }) Compare(exact, groups);
            Compare(exact, 0, running: true);
            Compare(exact, 0, running: true, missingWeight: true);
            Compare(exact, 2, missingWeight: true);
        }
        if (calls != Count || refusals != 6) throw new InvalidDataException("A channel normalization case is missing.");
        Console.Error.WriteLine(FormattableString.Invariant(
            $"PASS {calls} FX/IPC normalization calls against native PyTorch ATen and functional, {compared} FP32 values, maximum absolute error {error:G5}, {refusals} unsafe or unsupported calls refused."));

        void Compare(bool exact, int groups, bool running = false, bool missingWeight = false)
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            string name = groups == 0 ? "instance_norm" : "group_norm";
            var function = exact ? f.Attr(f.Attr(aten, name), "default") : f.Attr(functional, name);
            var none = f.Attr(builtins, "None");
            var enabled = f.Attr(builtins, "True");
            var disabled = f.Attr(builtins, "False");
            var epsilon = f.Invoke(builtins, "float", f.String("0.03125"));
            var momentum = f.Invoke(builtins, "float", f.String("0.1"));
            FxTensor[] tensors =
            [
                Tensor([2, 4, 2, 3], [.. Enumerable.Range(0, 48).Select(i => i < 6 ? 3f : (i * 13 % 31 - 17) / 4f)]),
                Tensor([4], [1.25f, -.5f, .25f, 2]), Tensor([4], [.125f, -.25f, -.375f, 0])
            ];
            nint[] Args(bool symbolic)
            {
                var args = tensors.Select((t, i) => symbolic
                    ? f.Invoke(graph, "placeholder", f.String($"x{i}")) : codec.Write(t)).ToArray();
                nint x = args[0], w = missingWeight ? none : args[1], b = args[2], mean = running ? args[1] : none;
                if (groups > 0) return exact ? [x, f.Integer(groups), w, b, epsilon, disabled]
                    : [x, f.Integer(groups), w, b, epsilon];
                return exact ? [x, w, b, mean, none, enabled, momentum, epsilon, disabled]
                    : [x, mean, none, w, b, enabled, momentum, epsilon];
            }
            var output = f.Invoke(graph, "call_function", function, f.Tuple(Args(true)));
            f.Invoke(graph, "output", output);
            if (running || missingWeight)
            {
                try { compiler.Read(f, 0, module); }
                catch (NotSupportedException) { refusals++; return; }
                throw new InvalidDataException("Accepted mutable or incomplete channel normalization inputs.");
            }
            var plan = compiler.Read(f, 0, module);
            if (plan.Region.Steps.Single().Call?.Name != name || !plan.TensorArguments.SequenceEqual([0, 1, 2]))
                throw new InvalidDataException("The graph reader changed normalization semantics.");
            int budget = 2048;
            var reference = codec.Read(f.Call(function, Args(false)), ref budget);
            var result = executor.Execute(plan.Region, tensors, default).Single();
            if (!result.Shape.SequenceEqual(reference.Shape) || result.Type != reference.Type)
                throw new InvalidDataException("Normalization changed dtype or shape.");
            var actual = MemoryMarshal.Cast<byte, float>(result.Data);
            var expected = MemoryMarshal.Cast<byte, float>(reference.Data);
            for (int i = 0; i < expected.Length; ++i)
            {
                double delta = Math.Abs(actual[i] - expected[i]);
                if (!(delta <= 2e-6 * (1 + Math.Abs(expected[i]))))
                    throw new InvalidDataException($"Mismatch for {name} at {i}. Expected {expected[i]}, got {actual[i]}.");
                error = Math.Max(error, delta);
                compared++;
            }
            calls++;
        }

        static FxTensor Tensor(int[] shape, ReadOnlySpan<float> values) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values).ToArray());
    }
}
