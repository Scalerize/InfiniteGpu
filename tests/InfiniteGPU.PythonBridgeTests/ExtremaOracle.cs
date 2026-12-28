using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Both projections must agree with ATen and a first-occurrence scan.
/// Signed zeros are checked bit for bit. Indices must refer to the selected source.</summary>
internal static class ExtremaOracle
{
    internal const int Count = 67;
    private enum Variant { Aten, Torch, Method }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        bool flatten = schema is { Name: "_aminmax", Overload: "" };
        var call = new FxAtenCall(schema.Name, schema.Overload, [0], flatten ? new() : new(new AtenInteger("dim", -1)));
        var region = new FxRegion(0, 1, [new(FxOp.Aten, 0, Call: call),
            new(FxOp.Aten, 0, Call: call with { Output = 1 })], [1, 2]);
        var input = Sample(schema.Name);
        var actual = Verify(new FxRegionExecutor(runtime, default, 4096), region, input, schema, flatten ? null : -1, false);
        if (schema.Name is not ("aminmax" or "_aminmax"))
        {
            var binding = FxBinding.ForExecution(region, [input], 4096, false, default);
            binding.ValidateOutputs(actual);
            foreach (long invalid in new long[] { -1, input.Shape[^1] })
            {
                byte[] forged = actual[1].Data.ToArray();
                BitConverter.TryWriteBytes(forged, invalid);
                try { binding.ValidateOutputs([actual[0], new(FxElementType.Int64, actual[1].Shape, forged)]); }
                catch (InvalidDataException) { continue; }
                throw new InvalidDataException("An out-of-range extremum index crossed the FX boundary.");
            }
        }
        try { _ = FxBinding.ForExecution(region, [input], 4096, true, default); }
        catch (NotSupportedException) { return; }
        throw new InvalidDataException("A paired extremum silently acquired a derivative.");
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
        int calls = 0, compared = 0;
        foreach (var name in new[] { "min", "max", "aminmax", "_aminmax" })
        foreach (var variant in Enum.GetValues<Variant>())
        foreach (int? axis in new int?[] { 0, 1, -1, null })
        foreach (bool keep in new[] { false, true })
        {
            bool both = name is "aminmax" or "_aminmax";
            if (!both && axis == null) continue;
            bool flatten = name == "_aminmax" && axis == null;
            if (name == "_aminmax" && (variant != Variant.Aten || flatten && keep)) continue;
            using var f = new Frame();
            var input = Sample(name);
            var codec = new Tensors(f, torch);
            var source = codec.Write(input);
            var schema = AtenOperations.Resolve(name, name == "aminmax" || flatten ? "" : "dim")!;
            var target = variant switch
            {
                Variant.Aten => f.Attr(f.Attr(aten, name), schema.Overload == "" ? "default" : "dim"),
                Variant.Torch => f.Attr(torch, name),
                _ => f.String(name)
            };
            var args = new List<(string, nint)>();
            if (!flatten) args.Add(("keepdim", f.Boolean(keep)));
            if (axis.HasValue) args.Add(("dim", f.Integer(axis.Value)));
            var kwargs = f.Own(Api.PyDict_New());
            foreach (var (key, value) in args)
                if (Api.PyDict_SetItemString(kwargs, key, value) != 0) throw Frame.Failed();
            Console.Error.WriteLine($"Checking {variant}.{name} dim={axis}, keep={keep}.");
            var native = variant == Variant.Method
                ? f.Own(Api.PyObject_Call(f.Attr(source, name), f.Tuple([]), kwargs))
                : f.CallNamed(target, source, args.ToArray());
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var node = f.Invoke(graph, "placeholder", f.String("x"));
            var pair = f.Invoke(graph, variant == Variant.Method ? "call_method" : "call_function",
                target, f.Tuple([node]), kwargs);
            nint Port(int index, string field) => variant == Variant.Aten
                ? f.Invoke(graph, "call_function", f.Attr(f.Import("operator"), "getitem"),
                    f.Tuple([pair, f.Integer(index)]))
                : f.Invoke(graph, "call_function", f.Attr(f.Import("builtins"), "getattr"),
                    f.Tuple([pair, f.String(field)]));
            f.Invoke(graph, "output", f.Tuple([Port(0, both ? "min" : "values"), Port(-1, both ? "max" : "indices")]));
            var plan = compiler.Read(f, calls, module);
            if (!plan.TupleResult || !plan.TensorArguments.SequenceEqual([0]))
                throw new InvalidDataException("Invalid extrema FX boundary.");
            var actual = Verify(executor, plan.Region, input, schema, axis, keep);
            int budget = 2048;
            for (int i = 0; i < actual.Count; i++)
            {
                var reference = codec.Read(f.Item(native, i), ref budget);
                Compare(reference, actual[i]);
                compared += reference.Data.Length / (reference.Type == FxElementType.Float32 ? 4 : 8);
            }
            calls++;
        }
        if (calls != Count || compared != 1054) throw new InvalidDataException("Missing extrema projections.");
        Console.Error.WriteLine($"PASS 5 ATen extrema signatures, {calls} FX/IPC calls, {compared} exact " +
            "values and indices vs PyTorch and an independent scan, including ties, signed zeros and NaNs.");
    }

    private static IReadOnlyList<FxTensor> Verify(IFxExecutor executor, FxRegion region, FxTensor input,
        LibrarySchema schema, int? axis, bool keep)
    {
        bool both = schema.Name is "aminmax" or "_aminmax";
        var binding = FxBinding.ForExecution(region, [input], 4096, false, default);
        if (binding.Program.Steps.Length != 2 || binding.Program.IsPairedExtremum(1) == both ||
            binding.Program.Steps.Any(step => !ReferenceEquals(step.Contract?.Schema, schema)) ||
            binding.Program.Steps[0].Operation is not ExtremumValue first || first.Positions.Axis != axis ||
            first.Positions.KeepDimensions != keep || first.Minimum != (schema.Name != "max") ||
            both && binding.Program.Steps[1].Operation is not ExtremumValue { Minimum: false })
            throw new InvalidDataException("Lost extrema projection or source identity.");
        var actual = executor.Execute(region, [input], default);
        if (actual.Count != 2) throw new InvalidDataException("Missing extremum output.");
        int dim = axis is null ? 0 : axis.Value < 0 ? axis.Value + input.Shape.Length : axis.Value;
        var data = MemoryMarshal.Cast<byte, float>(input.Data);
        int width = axis == null ? data.Length : input.Shape[dim];
        int stride = axis == null ? 1 : input.Shape.Skip(dim + 1).Aggregate(1, (a, b) => a * b);
        var shape = new List<int>();
        for (int i = 0; i < input.Shape.Length; i++)
            if (axis != null && i != dim) shape.Add(input.Shape[i]);
            else if (keep) shape.Add(1);
        for (int port = 0; port < 2; port++)
        {
            bool index = port == 1 && !both;
            bool minimum = schema.Name == "min" || both && port == 0;
            var result = new byte[data.Length / width * (index ? 8 : 4)];
            for (int i = 0; i < data.Length / width; ++i)
            {
                int start = i / stride * width * stride + i % stride;
                int best = 0;
                for (int j = 1; j < width; ++j)
                {
                    float candidate = data[start + j * stride], current = data[start + best * stride];
                    if (!float.IsNaN(current) && (float.IsNaN(candidate) ||
                        (minimum ? candidate < current : candidate > current))) best = j;
                }
                if (index) MemoryMarshal.Cast<byte, long>(result)[i] = best;
                else MemoryMarshal.Cast<byte, float>(result)[i] = data[start + best * stride];
            }
            Compare(new(index ? FxElementType.Int64 : FxElementType.Float32, [.. shape], result), actual[port]);
        }
        return actual;
    }

    private static void Compare(FxTensor expected, FxTensor actual)
    {
        if (expected.Type != actual.Type || !expected.Shape.SequenceEqual(actual.Shape) ||
            !expected.Data.SequenceEqual(actual.Data)) throw new InvalidDataException("Incorrect extremum tensor.");
    }

    private static FxTensor Sample(string name)
    {
        float[] numbers =
        [
            1, 8, 0, 0, 0, 0, 0, 0, 3, 5, 6, 9,
            11, 5, -12, 9, -15, 21, 21, -19, 12, 14, 16, -24
        ];
        if (name is not ("aminmax" or "_aminmax"))
        {
            numbers[0] = float.PositiveInfinity;
            numbers[1] = numbers[8] = numbers[10] = float.NaN;
            numbers[3] = numbers[4] = -0f;
            numbers[9] = float.NegativeInfinity;
        }
        return new(FxElementType.Float32, [2, 3, 4], MemoryMarshal.AsBytes(numbers.AsSpan()).ToArray());
    }
}
