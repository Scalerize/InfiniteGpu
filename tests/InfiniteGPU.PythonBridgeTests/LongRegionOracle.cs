using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class LongRegionOracle
{
    internal const int Count = 1;

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var compiler = new FxCompiler(scope, torch);
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        // Use the full dispatcher schema. aten.neg is normalized to a compact FxOp
        // and would leave the large metadata payload untested.
        const string operation = "negative";
        var target = scope.Attr(scope.Attr(aten, operation), "default");
        const int length = TensorRegion.MaximumSteps;
        using (var frame = new Frame())
        {
            var module = Graph(frame, length);
            try
            {
                compiler.Read(frame, 0, module, new CancellationToken(true));
                throw new InvalidDataException("A cancelled FX compilation completed.");
            }
            catch (OperationCanceledException) { }
            var plan = compiler.Read(frame, 0, module);
            if (plan.Region.Steps.Count != length || plan.Region.Steps.Where((step, index) =>
                    step.Op != FxOp.Aten || step.Call?.Name != operation || step.Input != index ||
                    step.Call.Slots is not [var inputSlot] || inputSlot != index).Any())
                throw new InvalidDataException("An FX overload was lost during compilation.");
            var input = new FxTensor(FxElementType.Float32, [1], BitConverter.GetBytes(2.5f));
            var output = executor.Execute(plan.Region, [input], default).Single();
            if (output.Type != input.Type || !output.Shape.SequenceEqual(input.Shape) ||
                !output.Data.AsSpan().SequenceEqual(input.Data))
                throw new InvalidDataException("Incorrect long ATen chain result.");
        }
        using (var frame = new Frame())
        {
            var module = Graph(frame, length + 1);
            try
            {
                compiler.Read(frame, 1, module);
                throw new InvalidDataException("An oversized FX graph was compiled.");
            }
            catch (NotSupportedException) { }
        }
        Console.Error.WriteLine($"PASS {length} typed ATen instructions in one FX request. " +
            "CPU result exact, cancelled compilation and extra step refused before IPC.");

        nint Graph(Frame f, int count)
        {
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var value = f.Invoke(graph, "placeholder", f.String("x"));
            for (int i = 0; i < count; ++i)
                value = f.Invoke(graph, "call_function", target, f.Tuple([value]));
            f.Invoke(graph, "output", value);
            return module;
        }
    }
}
