using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Compare the materialized values with PyTorch in the isolated interpreter.</summary>
internal static class ConversionOracle
{
    internal const int Count = 27;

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
        float[] numbers = [float.PositiveInfinity, float.NaN, 0, float.NegativeInfinity, -3.25f, .5f, -0f, 17];
        long[] indices = [long.MinValue, 0, long.MaxValue, -1, 16_777_217, -16_777_217, 2, 1];
        FxTensor mask = new(FxElementType.Bool, [2, 4], [1, 0, 0, 1, 1, 0, 1, 0]);
        FxTensor floats = new(FxElementType.Float32, [2, 4], MemoryMarshal.AsBytes(numbers.AsSpan()).ToArray());
        FxTensor integers = new(FxElementType.Int64, [2, 4], MemoryMarshal.AsBytes(indices.AsSpan()).ToArray());
        int calls = 0, compared = 0;
        foreach (var (name, overload) in new (string, string)[]
        {
            ("to", "dtype"), ("to", "dtype_layout"), ("_to_copy", "default"),
            ("type_as", "default"), ("to", "other")
        })
        {
            Compare(name, overload, floats, mask);
            Compare(name, overload, integers, floats);
            Compare(name, overload, mask, floats);
            Compare(name, overload, mask, integers);
            Compare(name, overload, integers, mask);
        }
        Compare("_cast_Float", "default", mask, floats);
        Compare("_cast_Long", "default", mask, integers);
        if (calls != Count) throw new InvalidDataException("A conversion case was skipped.");
        Console.Error.WriteLine($"PASS 7 ATen conversion signatures, {calls} FX/IPC calls and {compared} exact " +
            "values vs PyTorch including Int64 bounds, NaN, infinity and negative zero.");

        void Compare(string name, string overload, FxTensor input, FxTensor other)
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var x = f.Invoke(graph, "placeholder", f.String("x"));
            var target = f.Attr(f.Attr(aten, name), overload);
            var value = codec.Write(input);
            nint native, node;
            bool like = name == "type_as" || overload == "other";
            if (like)
            {
                var y = f.Invoke(graph, "placeholder", f.String("y"));
                node = f.Invoke(graph, "call_function", target, f.Tuple([x, y]));
                native = f.Call(target, value, codec.Write(other));
            }
            else if (name is "_cast_Float" or "_cast_Long")
            {
                node = f.Invoke(graph, "call_function", target, f.Tuple([x]));
                native = f.Call(target, value);
            }
            else
            {
                var type = f.Attr(torch, other.Type switch
                {
                    FxElementType.Float32 => "float32", FxElementType.Bool => "bool", _ => "int64"
                });
                var kwargs = f.Own(Api.PyDict_New());
                if (Api.PyDict_SetItemString(kwargs, "dtype", type) != 0) throw Frame.Failed();
                node = f.Invoke(graph, "call_function", target, f.Tuple([x]), kwargs);
                native = f.CallNamed(target, value, ("dtype", type));
            }
            f.Invoke(graph, "output", node);
            Console.Error.WriteLine($"Checking {name}.{overload} {input.Type} to {other.Type}.");
            var plan = compiler.Read(f, calls, module);
            FxTensor[] data = like ? [input, other] : [input];
            var bound = FxBinding.ForExecution(plan.Region, data, 1 << 20, false, default);
            var step = bound.Program.Steps.Single();
            if (step.Operation is not TensorConversion || step.Contract?.Schema?.Name != name ||
                step.Operation.Kind != (like ? OperationKind.CastLike : OperationKind.Cast))
                throw new InvalidDataException("Incorrect conversion binding.");
            var actual = executor.Execute(plan.Region, data, default).Single();
            int budget = 8192;
            var expected = codec.Read(native, ref budget);
            if (actual.Type != other.Type || expected.Type != other.Type || !input.Shape.SequenceEqual(actual.Shape) ||
                !input.Shape.SequenceEqual(expected.Shape) || !actual.Data.SequenceEqual(expected.Data))
                throw new InvalidDataException($"Incorrect {name} conversion from {input.Type} to {other.Type}.");
            compared += 8;
            calls++;
        }
    }
}
