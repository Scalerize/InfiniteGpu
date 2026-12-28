using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class FactoryOracle
{
    private static readonly string[] Names =
    [
        "new_full", "new_ones", "new_zeros", "_shape_as_tensor", "_neg_view_copy",
        "_dim_arange", "one_hot", "view_as", "reshape_as", "expand_as"
    ];
    internal const int Count = 11 + 23 + 13 + 2 + 2;
    internal static bool Matches(string name) => Names.Contains(name, StringComparer.Ordinal);

    private sealed record Example(FxTensor[] Inputs, AtenArguments Arguments, FxTensor Expected);

    private static Example Sample(string name)
    {
        var input = Float([2, 3], [1, 2, 3, 4, 5, 6]);
        var shape = new AtenIntegers("size", [2, 2]);
        return name switch
        {
            "new_full" => new([input], new(shape, new AtenInteger("fill_value", -5)), Float([2, 2], [-5, -5, -5, -5])),
            "new_ones" => new([input], new(shape), Float([2, 2], [1, 1, 1, 1])),
            "new_zeros" => new([input], new(shape), Float([2, 2], [0, 0, 0, 0])),
            "_neg_view_copy" => new([input], new(), Float([2, 3], [-1, -2, -3, -4, -5, -6])),
            "_shape_as_tensor" => new([input], new(), Long([2], [2, 3])),
            "_dim_arange" => new([input], new(new AtenInteger("dim", -1)), Long([3], [0, 1, 2])),
            "one_hot" => new([Long([2, 2], [2, 0, 1, 2])], new(new AtenInteger("num_classes", 3)),
                Long([2, 2, 3], [0, 0, 1, 1, 0, 0, 0, 1, 0, 0, 0, 1])),
            "view_as" or "reshape_as" => new([input, Float([3, 2], new float[6])], new(),
                Float([3, 2], [1, 2, 3, 4, 5, 6])),
            "expand_as" => new([Float([2, 1], [1, 2]), input], new(), Float([2, 3], [1, 1, 1, 2, 2, 2])),
            _ => throw new InvalidDataException("Unreviewed factory signature.")
        };
    }

    private static FxTensor Float(int[] shape, float[] items) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(items.AsSpan()).ToArray());
    private static FxTensor Long(int[] shape, long[] items) =>
        new(FxElementType.Int64, shape, MemoryMarshal.AsBytes(items.AsSpan()).ToArray());
    private static FxTensor Int32(int[] shape, int[] items) =>
        new(FxElementType.Int32, shape, MemoryMarshal.AsBytes(items.AsSpan()).ToArray());

    private static FxRegion Build(int call, int inputs, FxStep step)
    {
        if (step.Call?.Name is not ("view_as" or "reshape_as" or "expand_as"))
            return new(call, inputs, [step], [inputs]);
        var copy = new FxStep(FxOp.Aten, inputs, Call: new("clone", "", [inputs], new()));
        return new(call, inputs, [step, copy], [inputs + 1]);
    }

    internal static void Exercise(IRegionExecutor executor, LibrarySchema schema)
    {
        var example = schema.Inputs.Length == 0 ? Source(schema) : Sample(schema.Name);
        int n = example.Inputs.Length;
        var call = new FxAtenCall(schema.Name, schema.Overload, [.. Enumerable.Range(0, n)], example.Arguments);
        var graph = Build(0, n, new(FxOp.Aten, n == 0 ? -1 : 0, Call: call));
        var output = new FxRegionExecutor(executor, default, 4096).Execute(graph, example.Inputs, default).Single();
        Compare(schema.Name, example.Expected, output);
    }

    private static void Compare(string name, FxTensor expected, FxTensor actual)
    {
        if (expected.Type != actual.Type || !expected.Shape.AsSpan().SequenceEqual(actual.Shape))
            throw new InvalidDataException($"Factory metadata mismatch for {name}.");
        if (name.EndsWith("_window", StringComparison.Ordinal))
        {
            var left = MemoryMarshal.Cast<byte, float>(expected.Data);
            var right = MemoryMarshal.Cast<byte, float>(actual.Data);
            if (left.Length != right.Length) throw new InvalidDataException("Window length mismatch.");
            for (int i = 0; i < left.Length; i++)
                if (!(MathF.Abs(left[i] - right[i]) <= 2e-6f))
                    throw new InvalidDataException($"Window mismatch for {name} at {i}.");
        }
        else if (!expected.Data.AsSpan().SequenceEqual(actual.Data))
            throw new InvalidDataException($"Factory result mismatch for {name}.");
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
        var functional = scope.Attr(scope.Attr(torch, "nn"), "functional");
        var dispatcher = new AtenDispatcher(scope, torch, aten, scope.Import("builtins"));
        var graph = scope.Invoke(scope.Attr(torch, "fx"), "Graph");
        nint[] symbols = [scope.Invoke(graph, "placeholder", scope.String("x")),
            scope.Invoke(graph, "placeholder", scope.String("other"))];
        var slots = symbols.Select((symbol, i) => (symbol, i)).ToDictionary(x => x.symbol, x => x.i);
        int calls = 0, elements = 0;
        foreach (var name in Names) Check(name, highLevel: false);
        Check("one_hot", highLevel: true);
        RunSources(torch, aten, dispatcher, executor, ref calls, ref elements);
        CheckHighLevel(torch, dispatcher, executor, ref calls, ref elements);
        if (calls != Count) throw new InvalidDataException("A factory call was missed.");
        Console.Error.WriteLine($"PASS {calls} tensor factory and shape calls, {elements} exact values vs PyTorch.");

        void Check(string name, bool highLevel)
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var function = highLevel ? f.Attr(functional, name) : f.Attr(f.Attr(aten, name), "default");
            var kwargs = f.Own(Api.PyDict_New());
            var example = Sample(name);
            foreach (var arg in example.Arguments.Values)
            {
                var value = arg switch
                {
                    AtenInteger scalar => f.Integer(checked((int)scalar.Value)),
                    AtenIntegers list => f.Tuple(Array.ConvertAll(list.Values, item => f.Integer(checked((int)item)))),
                    _ => throw new InvalidDataException()
                };
                if (Api.PyDict_SetItemString(kwargs, arg.Name, value) != 0) throw Frame.Failed();
            }
            int n = example.Inputs.Length;
            var native = f.Own(Api.PyObject_Call(function, f.Tuple([.. example.Inputs.Select(i => codec.Write(i))]), kwargs));
            int budget = 4096;
            var expected = codec.Read(f.Invoke(native, "contiguous"), ref budget);
            Compare(name, example.Expected, expected);
            var step = dispatcher.Read(f, "call_function", function, f.Tuple(symbols.AsSpan(0, n)), kwargs, slots);
            if (step.Call?.Name != name) throw new InvalidDataException("Incorrect tensor factory opcode.");
            var actual = executor.Execute(Build(calls++, n, step), example.Inputs, default).Single();
            Compare(name, expected, actual);
            elements += actual.Data.Length / (actual.Type == FxElementType.Float32 ? 4 : 8);
        }
    }
}
