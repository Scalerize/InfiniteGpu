using System.Runtime.InteropServices;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class IndexOracle
{
    internal const int Count = 12;

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var builtins = scope.Import("builtins");
        var compiler = new FxCompiler(scope, torch);
        var getItem = scope.Attr(scope.Import("operator"), "getitem");
        var slice = scope.Attr(builtins, "slice");
        var none = scope.Attr(builtins, "None");
        var data = new FxTensor(FxElementType.Float32, [2, 3, 4], FloatBytes([.. Enumerable.Range(0, 24)
            .Select(i => (i - 7) * .125f)]));
        var mask = new FxTensor(FxElementType.Bool, [3, 1], [1, 0, 1]);
        var scalar = new FxTensor(FxElementType.Float32, [], FloatBytes([-2.125f]));
        var index = new FxTensor(FxElementType.Int64, [2, 3, 2], LongBytes([3, 3, 2, 0, 0, 1, 0, 2, 3, 2, 1, 2]));
        int calls = 0, values = 0;
        var fill = scope.Attr(aten, "masked_fill");
        Compare(scope.Attr(fill, "Scalar"), [data, mask],
            [scope.Invoke(builtins, "float", scope.String("-104.25"))], "masked_fill");
        Compare(scope.Attr(fill, "Tensor"), [data, mask, scalar], [], "masked_fill");
        Compare(scope.Attr(scope.Attr(aten, "take_along_dim"), "default"), [data, index],
            [scope.Integer(-1)], "take_along_dim");
        Compare(getItem, [data], [scope.Integer(-1)], "select");
        var tuple = scope.Tuple([scope.Call(slice, none), scope.Integer(-1),
            scope.Call(slice, scope.Integer(-3), none, scope.Integer(2))]);
        Compare(getItem, [data], [tuple], "slice", "select", "slice");
        foreach (var name in new[] { "zero", "zeros_like", "ones_like" })
            Compare(scope.Attr(scope.Attr(aten, name), "default"), [data], [], name);
        Compare(scope.Attr(scope.Attr(aten, "copy"), "default"), [data, scalar], [], "copy");
        Compare(scope.Attr(scope.Attr(aten, "fill"), "Tensor"), [data, scalar], [], "fill");
        Compare(scope.Attr(scope.Attr(aten, "fill"), "Scalar"), [data], [scope.Integer(-4)], "fill");
        Compare(scope.Attr(scope.Attr(aten, "full_like"), "default"), [data], [scope.Integer(7)], "full_like");
        if (calls != Count) throw new InvalidDataException("Incomplete FX index coverage.");
        Console.Error.WriteLine($"PASS {calls} FX/IPC indexing and fill calls, {values} exact values against native PyTorch.");

        void Compare(nint function, FxTensor[] tensors, nint[] arguments, params string[] names)
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var inputs = tensors.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"x{i}"))).ToArray();
            var operation = f.Invoke(graph, "call_function", function, f.Tuple([.. inputs, .. arguments]));
            var result = f.Invoke(graph, "call_function", f.Attr(torch, "clone"), f.Tuple([operation]));
            f.Invoke(graph, "output", result);
            var plan = compiler.Read(f, 0, module);
            if (!plan.Region.Steps.Select(s => s.Call?.Name).SequenceEqual(names.Append("clone")) ||
                !plan.TensorArguments.SequenceEqual(Enumerable.Range(0, tensors.Length)))
                throw new InvalidDataException("An index operation lost its tensor or ATen identity.");
            var native = f.Call(function, [.. tensors.Select(codec.Write), .. arguments]);
            int budget = 4096;
            var reference = codec.Read(f.Invoke(native, "contiguous"), ref budget);
            var output = executor.Execute(plan.Region, tensors, default).Single();
            if (!output.Shape.SequenceEqual(reference.Shape) || output.Type != reference.Type ||
                !output.Data.AsSpan().SequenceEqual(reference.Data)) throw new InvalidDataException("Index result mismatch.");
            values += output.Data.Length / sizeof(float);
            calls++;
        }

        static byte[] FloatBytes(ReadOnlySpan<float> input) => MemoryMarshal.AsBytes(input).ToArray();
        static byte[] LongBytes(ReadOnlySpan<long> input) => MemoryMarshal.AsBytes(input).ToArray();
    }
}
