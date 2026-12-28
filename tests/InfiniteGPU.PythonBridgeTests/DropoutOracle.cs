using System.Globalization;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Constrain inactive dropout to evaluation with no observable aliases.
/// The native call must leave the generator untouched, even at p=1.</summary>
internal static class DropoutOracle
{
    internal const int Count = 32;
    internal const int Writes = 4;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var executor = new FxRegionExecutor(runtime, default, 4096);
        var input = Sample();
        var accepted = Plan(.375);
        Verify(executor, schema, accepted, input, .375);
        Reject(accepted, true);
        Reject(Plan(.375, escape: true));
        if (schema.WritesState) Reject(Plan(.375, borrow: true));
        else
        {
            var relu = new FxStep(FxOp.Aten, 1, Call: new("relu_", "", [1], new()));
            Reject(new(0, 1, [accepted.Steps[0], relu, Clone(2)], [3]));
            var permute = new FxStep(FxOp.Aten, 0, Call: new("permute", "", [0],
                new(new AtenIntegers("dims", [0, 1, 3, 2]))));
            var alias = new FxStep(FxOp.Aten, 1, Call: new(schema.Name, "", [1],
                new(new AtenNumber("p", .25), new AtenFlag("train", false))));
            var view = new FxStep(FxOp.Aten, 2, Call: new("view_copy", "", [2], new(new AtenIntegers("size", [8]))));
            Reject(new(0, 1, [permute, alias, view], [3]));
        }
        Reject(Plan(0, training: true));
        Reject(Plan(.375, training: true));
        Reject(Plan(1, training: true));
        Reject(Plan(-.1));
        Reject(Plan(1.1));
        Reject(Plan(double.NaN));

        FxRegion Plan(double probability, bool training = false, bool escape = false, bool borrow = false)
        {
            var steps = new List<FxStep>();
            if (schema.WritesState && !borrow) steps.Add(Clone(0));
            int slot = steps.Count;
            steps.Add(new(FxOp.Aten, slot, Call: new(schema.Name, "", [slot],
                new(new AtenNumber("p", probability), new AtenFlag("train", training)))));
            if (!escape) steps.Add(Clone(steps.Count));
            return new(0, 1, [.. steps], [steps.Count]);
        }

        static FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));

        void Reject(FxRegion plan, bool training = false)
        {
            try { _ = FxBinding.ForExecution(plan, [input], 4096, training, default); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("A random, observable or invalid dropout escaped validation.");
        }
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
        var generatorState = scope.Attr(torch, "get_rng_state");
        var equal = scope.Attr(torch, "equal");
        var sameAddress = scope.Attr(scope.Import("operator"), "eq");
        var copy = scope.Attr(scope.Attr(aten, "clone"), "default");
        var compiler = new FxCompiler(scope, torch);
        int calls = 0;
        var before = scope.Call(generatorState);
        foreach (var name in new[] { "dropout", "alpha_dropout", "feature_dropout", "feature_alpha_dropout" })
        foreach (bool inplace in new[] { false, true })
        {
            var schema = AtenOperations.Resolve(inplace ? name + "_" : name, "")!;
            var exact = scope.Attr(scope.Attr(aten, schema.Name), "default");
            foreach (double p in new[] { 0, .375, 1 }) Compare(schema, exact, p, wrapper: false);
            if (name is "dropout" or "alpha_dropout")
            {
                var target = scope.Attr(functional, name);
                Compare(schema, target, null, wrapper: true);
                Compare(schema, target, .25, wrapper: true);
            }
        }
        if (calls != Count || Api.PyObject_IsTrue(scope.Call(equal, before, scope.Call(generatorState))) != 1)
            throw new InvalidDataException("Incomplete dropout coverage or changed generator state.");
        Console.Error.WriteLine($"PASS 8 ATen evaluation-only dropout signatures, {calls} FX/IPC calls, " +
            $"{calls * 8} bitwise FP32 values vs PyTorch. Alias confined and generator state unchanged.");

        void Compare(LibrarySchema schema, nint target, double? probability, bool wrapper)
        {
            using var f = new Frame();
            var input = Sample();
            var codec = new Tensors(f, torch);
            var source = codec.Write(input);
            var args = new List<(string, nint)> { (wrapper ? "training" : "train", f.Boolean(false)) };
            if (wrapper) args.Add(("inplace", f.Boolean(schema.WritesState)));
            if (probability.HasValue) args.Add(("p", f.Call(f.Attr(f.Import("builtins"), "float"),
                f.String(probability.Value.ToString(CultureInfo.InvariantCulture)))));
            var kwargs = f.Own(Api.PyDict_New());
            foreach (var (key, value) in args)
                if (Api.PyDict_SetItemString(kwargs, key, value) != 0) throw Frame.Failed();
            Console.Error.WriteLine($"Checking {schema.Name} evaluation only, wrapper={wrapper}, p={probability ?? .5}.");
            var operand = schema.WritesState ? f.Call(copy, source) : source;
            var result = f.CallNamed(target, operand, args.ToArray());
            if (Api.PyObject_IsTrue(f.Call(sameAddress, f.Invoke(operand, "data_ptr"), f.Invoke(result, "data_ptr"))) != 1)
                throw new InvalidDataException("An evaluation dropout produced an unexpected allocation.");
            int remaining = 128;
            var reference = codec.Read(f.Call(copy, result), ref remaining);
            if (!reference.Data.SequenceEqual(input.Data)) throw new InvalidDataException("Native dropout changed the input.");
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var node = f.Invoke(graph, "placeholder", f.String("x"));
            if (schema.WritesState) node = f.Invoke(graph, "call_function", copy, f.Tuple([node]));
            node = f.Invoke(graph, "call_function", target, f.Tuple([node]), kwargs);
            node = f.Invoke(graph, "call_function", copy, f.Tuple([node]));
            f.Invoke(graph, "output", node);
            var plan = compiler.Read(f, calls++, module);
            Verify(executor, schema, plan.Region, input, probability ?? .5);
        }
    }

    private static void Verify(IFxExecutor executor, LibrarySchema schema, FxRegion region, FxTensor input, double p)
    {
        var program = FxBinding.ForExecution(region, [input], 4096, false, default).Program;
        var step = program.Steps[schema.WritesState ? 1 : 0];
        if (step.Operation is not InactiveDropout operation || operation.Probability != p ||
            step.Contract is not { } contract || !ReferenceEquals(contract.Schema, schema) ||
            !contract.Effects.HasFlag(OperatorEffects.Opaque) ||
            contract.Effects.HasFlag(OperatorEffects.State) != schema.WritesState)
            throw new InvalidDataException("Evaluation dropout lost the reviewed source contract.");
        var actual = executor.Execute(region, [input], default).Single();
        if (actual.Type != input.Type || !actual.Shape.SequenceEqual(input.Shape) ||
            !actual.Data.SequenceEqual(input.Data)) throw new InvalidDataException("Incorrect evaluation dropout.");
    }

    private static FxTensor Sample()
    {
        float[] values = [0, -0f, .25f, -.75f, 4, float.NaN, float.PositiveInfinity, float.NegativeInfinity];
        return new(FxElementType.Float32, [1, 2, 2, 2], MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    }
}
