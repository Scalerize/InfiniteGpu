using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ScaleOracle
{
    internal const int Calls = 18, Mutations = 2, Destinations = 2;

    private static FxTensor Vector(int[] shape, params float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    private static FxTensor Scalar(float value) => Vector([], value);
    private static FxTensor Counter(int value) => new(FxElementType.Int32, [], BitConverter.GetBytes(value));

    private sealed record Scenario(FxTensor[] Input, FxTensor[] Expected, AtenArguments Args);

    private static Scenario Case(LibrarySchema schema, int index)
    {
        // Generated PyTorch 2.10 out variants write gradients or scale only.
        // In-place operations and functional results carry the updated state.
        bool destination = schema.Inputs[^1].Out;
        if (AtenOperations.IsScaleList(schema))
        {
            float value = index == 0 ? 2 : index == 1 ? float.PositiveInfinity : float.MaxValue;
            float last = index == 1 ? float.NaN : -8;
            float inv = index == 2 ? 2 : .5f;
            return new([Vector([2,2], -0f, value, -2, 4), Vector([3], 7, 0, last),
                Scalar(index == 0 ? 1 : 0), Scalar(inv)],
                [Vector([2,2], -0f, value * inv, -2 * inv, 4 * inv), Vector([3], 7 * inv, 0, last * inv),
                Scalar(index == 0 || !destination && index == 1 ? 1 : 0)], new());
        }
        var args = new AtenArguments(new AtenNumber("scale_growth_factor", 2),
            new AtenNumber("scale_backoff_factor", .5), new AtenInteger("growth_interval", 4));
        return index switch
        {
            0 => new([Scalar(8),Counter(2),Scalar(0)], [Scalar(8),Counter(destination ? 2 : 3)], args),
            1 => new([Scalar(8),Counter(3),Scalar(0)], [Scalar(16),Counter(destination ? 3 : 0)], args),
            _ => new([Scalar(8),Counter(3),Scalar(1)], [Scalar(4),Counter(destination ? 3 : 0)], args)
        };
    }

    private static T[] Prepare<T>(LibrarySchema schema, T[] input, Func<T,T> clone)
    {
        var items = input.ToList();
        if (!schema.WritesState) return input;
        int n = input.Length - 2;
        items[n] = clone(input[n]);
        for (int i = 0; i < n; ++i)
            if (schema.Overload == "out") items.Add(clone(input[i]));
            else items[i] = clone(input[i]);
        return [.. items];
    }

    private static void Verify(LibrarySchema schema, FxTensor[] reference, IReadOnlyList<FxTensor> values)
    {
        if (reference.Length != values.Count) throw new InvalidDataException("A scale projection was lost.");
        for (int i = 0; i < reference.Length; ++i)
        {
            var a = reference[i];
            var b = values[i];
            if (a.Type != b.Type || !a.Shape.SequenceEqual(b.Shape) || a.Data.Length != b.Data.Length)
                throw new InvalidDataException("Gradient or counter layout changed.");
            for (int j = 0; j < a.Data.Length; j += 4)
                if (BitConverter.ToInt32(a.Data, j) != BitConverter.ToInt32(b.Data, j) &&
                    !(a.Type == FxElementType.Float32 && float.IsNaN(BitConverter.ToSingle(a.Data, j)) &&
                      float.IsNaN(BitConverter.ToSingle(b.Data, j))))
                    throw new InvalidDataException($"Mismatch for {schema.Signature}, tensor {i}, element {j / 4}.");
        }
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        bool list = AtenOperations.IsScaleList(schema);
        var sample = Case(schema, 1);
        int n = sample.Input.Length;
        var steps = new List<FxStep>();
        int Clone(int src)
        {
            steps.Add(new(FxOp.Aten, src, Call: new("clone", "", [src], new())));
            return n + steps.Count - 1;
        }
        int[] slots = Prepare(schema, Enumerable.Range(0,n).ToArray(), Clone);
        var call = new FxAtenCall(schema.Name, schema.Overload, slots, sample.Args);
        var group = FxOptimizers.Emit(call, n, steps);
        var outputs = group.Results.SelectMany(a => a).Select(Clone).ToArray();
        var graph = new FxRegion(0, n, steps, outputs);
        Verify(schema, sample.Expected, new FxRegionExecutor(runtime, default, 1 << 20).Execute(graph, sample.Input, default));
        if (!list) Reject(graph, [sample.Input[0],Counter(4),sample.Input[2]]);
        if (!list && schema.Inputs[^1].Out)
        {
            var binding = FxBinding.ForExecution(graph, sample.Input, 1 << 20, false, default);
            // A different counter inside the interval is still an invalid out result.
            bool rejected = false;
            try { binding.ValidateOutputs([sample.Expected[0], Counter(1)]); }
            catch (InvalidDataException) { rejected = true; }
            if (!rejected) throw new InvalidDataException("A modified read-only scale counter was accepted.");
        }
        if (schema.WritesState) Reject(graph with { Outputs = [.. outputs, group.Results[1][0]] }, sample.Input);

        static void Reject(FxRegion region, FxTensor[] input)
        {
            try { _ = FxBinding.ForExecution(region, input, 1 << 20, false, default); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("An invalid scale state escaped.");
        }
    }

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        nint torch = scope.Import("torch"), aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        nint builtins = scope.Import("builtins"), none = scope.Attr(builtins, "None");
        nint getItem = scope.Attr(scope.Import("operator"), "getitem");
        nint clone = scope.Attr(scope.Attr(aten, "clone"), "default");
        var compiler = new FxCompiler(scope, torch);
        int calls = 0, values = 0;
        foreach (var schema in AtenOperations.Signatures.Select(id => AtenOperations.Resolve(id.Name, id.Overload)!)
            .Where(AtenOperations.IsScaling).OrderBy(s => s.Signature, StringComparer.Ordinal))
        for (int i = 0; i < 3; ++i)
        {
            bool list = AtenOperations.IsScaleList(schema);
            int n = list ? 2 : 1;
            var sample = Case(schema, i);
            var input = sample.Input;
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var op = f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
            var symbols = input.Select((_, j) => f.Invoke(graph, "placeholder", f.String($"arg{j}"))).ToArray();
            var tensors = input.Select(codec.Write).ToArray();
            nint Call(nint fn, params nint[] args) => f.Invoke(graph, "call_function", fn, f.Tuple(args));
            nint[] Evaluate(bool native)
            {
                var slots = Prepare(schema, native ? tensors : symbols, s => native ? f.Call(clone, s) : Call(clone, s));
                nint Group(int start) => list ? f.Call(f.Attr(builtins, "list"), f.Tuple(slots.AsSpan(start,n))) : slots[start];
                nint[] args = list ? [Group(0),slots[n],slots[n+1]] :
                    [slots[0],slots[1],slots[2],f.Invoke(builtins,"float",f.String("2")),
                     f.Invoke(builtins,"float",f.String("0.5")),f.Integer(4)];
                nint kwargs = f.Own(Api.PyDict_New());
                int first = schema.Overload == "out" ? input.Length : 0;
                if (first != 0 && Api.PyDict_SetItemString(kwargs, "out", Group(first)) != 0) throw Frame.Failed();
                nint ret = native ? f.Own(Api.PyObject_Call(op, f.Tuple(args), kwargs)) :
                    f.Invoke(graph, "call_function", op, f.Tuple(args), kwargs);
                nint Get(nint item, int port) => native ? f.Item(item, port) : Call(getItem, item, f.Integer(port));
                if (!schema.WritesState)
                {
                    if (native && Frame.Count(ret) != 2) throw new InvalidDataException("Missing scale projection.");
                    var result = Get(ret, 0);
                    return list ? [Get(result, 0),Get(result, 1),Get(ret, 1)] : [result,Get(ret, 1)];
                }
                if (native && list && ret != none) throw new InvalidDataException("Unscale mutation must return None.");
                return list ? [slots[first],slots[first+1],slots[n]] : [ret,slots[1]];
            }
            f.Invoke(graph, "output", f.Tuple([.. Evaluate(false).Select(s => Call(clone,s))]));
            var compiled = compiler.Read(f, calls, module);
            if (!compiled.TensorArguments.SequenceEqual(Enumerable.Range(0,input.Length)) ||
                compiled.Region.Steps.Count(s => s.Call?.Name == schema.Name && s.Call.Overload == schema.Overload) != n + 1)
                throw new InvalidDataException("Lost scale state or overload.");
            int budget = 1 << 20;
            var expected = Evaluate(true).Select(t => codec.Read(f.Invoke(t, "contiguous"), ref budget)).ToArray();
            Verify(schema, input, tensors.Select(t => codec.Read(t, ref budget)).ToArray());
            Verify(schema, sample.Expected, expected);
            Verify(schema, expected, executor.Execute(compiled.Region, input, default));
            values += expected.Sum(t => t.Data.Length / 4);
            calls++;
        }
        if (calls != Calls) throw new InvalidDataException("Incomplete scale coverage.");
        Console.Error.WriteLine($"PASS {calls} PyTorch AMP calls, {values} exact values including NaN locations, signs and counters.");
    }
}
