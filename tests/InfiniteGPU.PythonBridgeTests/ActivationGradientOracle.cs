using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ActivationGradientOracle
{
    private sealed record Case(string Name, params AtenArgument[] Options);
    private static readonly Case[] Cases =
    [
        new("threshold_backward", new AtenNumber("threshold", .25)),
        new("leaky_relu_backward", new AtenNumber("negative_slope", -.2), new AtenFlag("self_is_result", false)),
        new("leaky_relu_backward", new AtenNumber("negative_slope", .125), new AtenFlag("self_is_result", true)),
        new("hardtanh_backward", new AtenInteger("min_val", -1), new AtenNumber("max_val", .5)),
        new("hardsigmoid_backward"), new("hardswish_backward"),
        new("hardshrink_backward", new AtenNumber("lambd", .5)),
        new("softshrink_backward", new AtenNumber("lambd", .25)),
        new("sigmoid_backward"), new("tanh_backward"), new("silu_backward"),
        new("softplus_backward", new AtenNumber("beta", 1.5), new AtenNumber("threshold", .75)),
        new("mish_backward"),
        new("elu_backward", new AtenNumber("alpha", .7), new AtenInteger("scale", 1),
            new AtenInteger("input_scale", 1), new AtenFlag("is_result", false)),
        new("elu_backward", new AtenNumber("alpha", .7), new AtenInteger("scale", 1),
            new AtenInteger("input_scale", 1), new AtenFlag("is_result", true)),
        new("gelu_backward"), new("gelu_backward", new AtenText("approximate", "tanh"))
    ];

    internal const int Writes = 13;

    internal static void Threshold(string runtime, string model)
    {
        float[] x = [-3, -.75f, -.5f, 0, .5f, .75f, 1, 4];
        var input = new FxTensor(FxElementType.Float32, [2, 4], MemoryMarshal.AsBytes(x.AsSpan()).ToArray());
        var sample = new TensorCase([input], new(new AtenNumber("threshold", .5), new AtenNumber("value", -2)),
            [-2, -2, -2, -2, -2, .75f, 1, 4], Functional: true);
        TensorOracle.Run(runtime, model, "threshold and its derivative", 2,
            schema => schema is { Name: "threshold", Overload: "" }, _ => [sample], gradients: true);
    }

    internal static int Count => Variants().Count();

    private static IEnumerable<(Case Sample, string Overload)> Variants()
    {
        foreach (var item in Cases)
        {
            yield return (item, "");
            if (item.Name != "mish_backward")
                yield return (item, item.Name == "hardswish_backward" ? "out" : "grad_input");
        }
    }

    private static FxTensor[] Data()
    {
        float[] x = [-20f, -4, -3, -2.999f, -1, -.5f, -.25f, -.01f, -0f, 0, .01f, .25f,
            .5f, .501f, 1, 2.999f, 3, 4, 8, 24];
        float[] g = [.. Enumerable.Range(0, x.Length).Select(i => (i % 2 == 0 ? i + 1 : -i) * .125f)];
        return [Tensor(g), Tensor(x)];

        static FxTensor Tensor(float[] data) =>
            new(FxElementType.Float32, [4, 5], MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
    }

    internal static void Exercise(RegionRuntime runtime, LibrarySchema schema)
    {
        var executor = new FxRegionExecutor(runtime, default, 4096);
        var item = Cases.First(c => c.Name == schema.Name);
        int[] operands = schema.WritesState ? [0, 1, 2] : [0, 1];
        var call = new FxAtenCall(item.Name, schema.Overload, operands, new(item.Options));
        var step = new FxStep(FxOp.Aten, 0, Call: call);
        FxRegion region = schema.WritesState ? new(0, 2, [Clone(0), step, Clone(3)], [4]) : new(0, 2, [step], [2]);
        var inputs = Data();
        Validate(region, schema, inputs);
        if (schema.WritesState)
        {
            Refuse(region, training: true);
            var escaped = step with { Call = call with { Slots = [0, 1, 0] } };
            Refuse(new(0, 2, [escaped, Clone(2)], [3]), training: false);
        }
        var result = executor.Execute(region, inputs, default).Single();
        if (!result.Shape.AsSpan().SequenceEqual([4, 5]) ||
            MemoryMarshal.Cast<byte, float>(result.Data).ToArray().Any(v => !float.IsFinite(v)))
            throw new InvalidDataException("Invalid activation derivative.");

        static FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));

        void Refuse(FxRegion invalid, bool training)
        {
            try { _ = FxBinding.ForExecution(invalid, inputs, 4096, training, default); }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("A derivative was allowed to write into an observable destination.");
        }
    }

    private static void Validate(FxRegion region, LibrarySchema schema, FxTensor[] inputs)
    {
        var step = FxBinding.ForExecution(region, inputs, 4096, false, default).Program.Steps
            .Single(s => s.Operation is ActivationGradient);
        if (!ReferenceEquals(step.Contract?.Schema, schema))
            throw new InvalidDataException("A derivative lost the source overload.");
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
        var builtins = scope.Import("builtins");
        var compiler = new FxCompiler(scope, torch);
        var clone = scope.Attr(scope.Attr(aten, "clone"), "default");
        var inputs = Data();
        int calls = 0, elements = 0;
        float max = 0;
        foreach (var (item, overload) in Variants())
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var g = f.Invoke(graph, "placeholder", f.String("g"));
            var x = f.Invoke(graph, "placeholder", f.String("x"));
            var function = f.Attr(f.Attr(aten, item.Name), overload == "" ? "default" : overload);
            var schema = AtenOperations.Resolve(item.Name, overload) ?? throw new InvalidDataException(item.Name);
            var keywords = new List<(string, nint)> { (schema.Inputs[1].Name, codec.Write(inputs[1])) };
            var kwargs = f.Own(Api.PyDict_New());
            if (Api.PyDict_SetItemString(kwargs, schema.Inputs[1].Name, x) != 0) throw Frame.Failed();
            foreach (var arg in item.Options)
            {
                var value = arg switch
                {
                    AtenInteger a => f.Integer(checked((int)a.Value)),
                    AtenNumber a => f.Invoke(builtins, "float", f.String(a.Value.ToString("R",
                        System.Globalization.CultureInfo.InvariantCulture))),
                    AtenText a => f.String(a.Value),
                    AtenFlag a => f.Attr(builtins, a.Value ? "True" : "False"),
                    _ => throw new InvalidDataException(item.Name)
                };
                keywords.Add((arg.Name, value));
                if (Api.PyDict_SetItemString(kwargs, arg.Name, value) != 0) throw Frame.Failed();
            }

            nint seed = codec.Write(inputs[0]), destination = 0;
            if (schema.WritesState)
            {
                string key = schema.Inputs[^1].Name;
                destination = f.Call(clone, seed);
                keywords.Add((key, destination));
                if (Api.PyDict_SetItemString(kwargs, key, Copy(g)) != 0) throw Frame.Failed();
            }
            Console.Error.WriteLine($"Checking {item.Name}.{overload}.");
            nint native = f.CallNamed(function, seed, [.. keywords]);
            int budget = 4096;
            var expected = codec.Read(native, ref budget);
            if (destination != 0 && !codec.Read(destination, ref budget).Data.SequenceEqual(expected.Data) ||
                !codec.Read(seed, ref budget).Data.SequenceEqual(inputs[0].Data))
                throw new InvalidDataException("Incorrect activation derivative destination.");
            var computed = f.Invoke(graph, "call_function", function, f.Tuple([g]), kwargs);
            f.Invoke(graph, "output", schema.WritesState ? Copy(computed) : computed);
            var plan = compiler.Read(f, calls++, module);
            if (!plan.TensorArguments.SequenceEqual([0, 1])) throw new InvalidDataException(item.Name);
            Validate(plan.Region, schema, inputs);
            var result = executor.Execute(plan.Region, inputs, default).Single();
            if (expected.Type != result.Type || !expected.Shape.AsSpan().SequenceEqual(result.Shape))
                throw new InvalidDataException(item.Name);
            var reference = MemoryMarshal.Cast<byte, float>(expected.Data);
            var output = MemoryMarshal.Cast<byte, float>(result.Data);
            for (int i = 0; i < reference.Length; i++)
            {
                float error = MathF.Abs(reference[i] - output[i]);
                if (!(error <= 2e-6f * (1 + MathF.Abs(reference[i]))))
                    throw new InvalidDataException($"{item.Name} at {i}: {output[i]} vs {reference[i]}.");
                max = MathF.Max(error, max);
            }
            elements += output.Length;

            nint Copy(nint value) => f.Invoke(graph, "call_function", clone, f.Tuple([value]));
        }
        int signatures = Variants().Select(v => (v.Sample.Name, v.Overload)).Distinct().Count();
        if (signatures != 14 + Writes || calls != 33) throw new InvalidDataException("Incomplete activation coverage.");
        Console.Error.WriteLine($"PASS {signatures} ATen activation backward signatures, " +
            $"{calls} FX/IPC calls, {elements} values vs native PyTorch, maximum absolute error {max:G6}.");
    }
}
