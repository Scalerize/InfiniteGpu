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

internal static class OptimizerOracle
{
    internal const int Count = 24, Mutations = 8, Destinations = 8;
    private const int Lanes = 2;

    private sealed class Sample(LibrarySchema schema)
    {
        public readonly int Ports = AtenOperations.OptimizerPorts(schema);
        public readonly bool Rate = AtenOperations.HasTensorRate(schema);
        public readonly bool Destination = schema.Inputs[^1].Out;
        public readonly int Parameters = schema.Inputs.Count(p => p.List && !p.Out);
        private readonly string _name = schema.Name.TrimEnd('_');

        public FxTensor[] Input()
        {
            var result = new List<FxTensor>();
            for (int field = 0; field < Parameters; ++field)
            for (int lane = 0; lane < Lanes; ++lane)
            {
                if (field == Parameters - 1 && _name != "_fused_sgd") result.Add(Scalar(2 + lane));
                else
                {
                    float[] row = [.. Enumerable.Range(0, lane == 0 ? 3 : 10).Select(i => field switch
                    {
                        0 => (i - 3) * .5f, 1 => (i % 5 - 2) * .75f,
                        2 => .25f, 3 => .5f, _ => .625f
                    })];
                    result.Add(new(FxElementType.Float32, lane == 0 ? [3] : [2,5], MemoryMarshal.AsBytes(row.AsSpan()).ToArray()));
                }
            }
            if (Rate) result.Add(Scalar(.25f));
            return [.. result];
        }

        public AtenArguments Options()
        {
            List<AtenArgument> args = [new AtenNumber("weight_decay", .125), new AtenFlag("maximize", Rate)];
            if (!Rate) args.Add(new AtenNumber("lr", .25));
            if (_name == "_fused_sgd")
            {
                args.Add(new AtenNumber("momentum", .5));
                args.Add(new AtenNumber("dampening", 0));
                args.Add(new AtenFlag("nesterov", true));
                args.Add(new AtenFlag("is_first_step", Destination));
            }
            else
            {
                args.Add(new AtenNumber("eps", .125));
                if (_name == "_fused_adagrad") args.Add(new AtenNumber("lr_decay", .25));
                else
                {
                    args.Add(new AtenNumber("beta1", .5));
                    args.Add(new AtenNumber("beta2", .75));
                    args.Add(new AtenFlag("amsgrad", true));
                }
            }
            return new([.. args]);
        }

        public T[] Prepare<T>(T[] inputs, Func<T,T> clone)
        {
            var slots = inputs.ToList();
            if (schema.WritesState)
            {
                for (int i = Destination ? Lanes : 0; i < Ports * Lanes; ++i) slots[i] = clone(inputs[i]);
                if (Destination)
                    for (int i = 0; i < Lanes; ++i) slots.Add(clone(inputs[i]));
            }
            return [.. slots];
        }

        public FxTensor[] Expected(FxTensor[] inputs)
        {
            var expected = new List<FxTensor>();
            for (int field = 0; field < Ports; ++field)
            for (int lane = 0; lane < Lanes; ++lane)
            {
                // PyTorch 2.10's generated out kernels copy only the parameter list.
                // The in-place and functional forms also expose the updated states.
                if (Destination && field > 0 || field == 1 || field == 3 && _name == "_fused_adagrad")
                {
                    expected.Add(inputs[field * Lanes + lane]);
                    continue;
                }
                var item = inputs[lane];
                var values = MemoryMarshal.Cast<byte,float>(item.Data);
                var gradients = MemoryMarshal.Cast<byte,float>(inputs[Lanes + lane].Data);
                float[] target = new float[values.Length];
                for (int i = 0; i < values.Length; ++i)
                {
                    double p = values[i], g = (Rate ? -1 : 1) * gradients[i];
                    if (_name == "_fused_adamw") p *= 1 - .25 * .125;
                    else g += p * .125;
                    double momentum = g + (Destination ? 0 : .125);
                    double sum = .25 + g * g;
                    double mean = (.25 + g) / 2;
                    double variance = .375 + g * g / 4;
                    double max = Math.Max(.625, variance);
                    double unbiased = mean / (1 - Math.Pow(.5, 2 + lane));
                    double divisor = Math.Sqrt(max / (1 - Math.Pow(.75, 2 + lane))) + .125;
                    target[i] = (float)(_name switch
                    {
                        "_fused_sgd" => field == 0 ? p - .25 * (g + .5 * momentum) : momentum,
                        "_fused_adagrad" => field == 0 ? p - g / ((5 + lane) * (Math.Sqrt(sum) + .125)) : sum,
                        _ => field switch { 0 => p - .25 * unbiased / divisor, 2 => mean, 3 => variance, _ => max }
                    });
                }
                expected.Add(item with { Data = MemoryMarshal.AsBytes(target.AsSpan()).ToArray() });
            }
            return [.. expected];
        }
    }

    private static FxTensor Scalar(float value) => new(FxElementType.Float32, [], BitConverter.GetBytes(value));

    private static int Compare(LibrarySchema schema, FxTensor[] expected, IReadOnlyList<FxTensor> actual)
    {
        if (actual.Count != expected.Length) throw new InvalidDataException("A state list was lost.");
        int count = 0;
        for (int i = 0; i < expected.Length; ++i)
        {
            if (actual[i].Type != FxElementType.Float32 || !actual[i].Shape.SequenceEqual(expected[i].Shape) ||
                actual[i].Data.Length != expected[i].Data.Length) throw new InvalidDataException("Wrong optimizer port.");
            if (schema.Inputs[^1].Out && i >= Lanes && !expected[i].Data.AsSpan().SequenceEqual(actual[i].Data))
                throw new InvalidDataException($"Changed auxiliary state {i} for {schema.Signature}.");
            var left = MemoryMarshal.Cast<byte,float>(expected[i].Data);
            var right = MemoryMarshal.Cast<byte,float>(actual[i].Data);
            for (int j = 0; j < left.Length; ++j)
                if (!(Math.Abs(left[j] - right[j]) <= 3e-6f * Math.Max(1f, Math.Abs(left[j]))))
                    throw new InvalidDataException($"{schema.Signature}, state {i}, element {j}: {left[j]} vs {right[j]}.");
            count += left.Length;
        }
        return count;
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var sample = new Sample(schema);
        var input = sample.Input();
        var steps = new List<FxStep>();
        int Clone(int src)
        {
            steps.Add(new(FxOp.Aten, src, Call: new("clone", "", [src], new())));
            return input.Length + steps.Count - 1;
        }
        var slots = sample.Prepare(Enumerable.Range(0, input.Length).ToArray(), Clone);
        int start = steps.Count;
        var call = new FxAtenCall(schema.Name, schema.Overload, slots, sample.Options());
        var group = FxOptimizers.Emit(call, input.Length, steps);
        var outputs = group.Results.SelectMany(a => a).Select(Clone).ToArray();
        var graph = new FxRegion(0, input.Length, steps, outputs);
        Compare(schema, sample.Expected(input), new FxRegionExecutor(runtime, default, 1 << 20).Execute(graph, input, default));
        if (sample.Parameters > 3) Reject(graph, [.. input.Take((sample.Parameters - 1) * Lanes),
            Scalar(0), .. input.Skip((sample.Parameters - 1) * Lanes + 1)]);
        if (sample.Rate) Reject(graph, [.. input[..^1], Scalar(float.NaN)]);
        if (schema.WritesState)
        {
            var foreign = steps.ToArray();
            for (int i = start; i < start + sample.Ports; ++i)
            {
                var old = foreign[i].Call!;
                int[] operands = [.. old.Slots];
                operands[1] = Lanes;
                foreign[i] = foreign[i] with { Call = old with { Slots = operands } };
            }
            Reject(graph with { Steps = foreign }, input);
            Reject(graph with { Outputs = [.. outputs, group.Results[1][0]] }, input);
        }

        static void Reject(FxRegion region, FxTensor[] values)
        {
            try { _ = FxBinding.ForExecution(region, values, 1 << 20, false, default); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("Unsafe optimizer state escaped.");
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
        int calls = 0, values = 0, nulls = 0;
        foreach (var schema in AtenOperations.Signatures.Select(id => AtenOperations.Resolve(id.Name, id.Overload)!)
            .Where(AtenOperations.IsOptimizer).OrderBy(s => s.Signature, StringComparer.Ordinal))
        {
            using var f = new Frame();
            var sample = new Sample(schema);
            var input = sample.Input();
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var op = f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
            var symbols = input.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            var tensors = input.Select(codec.Write).ToArray();
            nint Call(nint fn, params nint[] args) => f.Invoke(graph, "call_function", fn, f.Tuple(args));
            nint[] RunOne(bool native)
            {
                var sources = sample.Prepare(native ? tensors : symbols, s => native ? f.Call(clone, s) : Call(clone, s));
                nint ListAt(int index) => f.Call(f.Attr(builtins, "list"), f.Tuple(sources.AsSpan(index, Lanes)));
                nint args = f.Tuple([.. Enumerable.Range(0, sample.Parameters).Select(i => ListAt(i * Lanes))]);
                var kw = f.Own(Api.PyDict_New());
                void Set(string name, nint value)
                {
                    if (Api.PyDict_SetItemString(kw, name, value) != 0) throw Frame.Failed();
                }
                if (sample.Rate) Set("lr", sources[input.Length - 1]);
                if (sample.Destination) Set("out", ListAt(input.Length));
                foreach (var arg in sample.Options().Values)
                    Set(arg.Name, arg switch
                    {
                        AtenFlag b => f.Boolean(b.Value),
                        AtenNumber x => f.Invoke(builtins, "float", f.String(x.Value.ToString("R", CultureInfo.InvariantCulture))),
                        _ => throw new InvalidDataException("Unexpected option.")
                    });
                nint result = native ? f.Own(Api.PyObject_Call(op, args, kw)) : f.Invoke(graph, "call_function", op, args, kw);
                if (native && schema.WritesState)
                {
                    if (result != none) throw new InvalidDataException("Unexpected mutation return value.");
                    nulls++;
                }
                if (native && !schema.WritesState && Frame.Count(result) != sample.Ports)
                    throw new InvalidDataException("Missing state.");
                var outputs = new List<nint>();
                for (int port = 0; port < sample.Ports; ++port)
                {
                    nint group = schema.WritesState ? 0 : native ? f.Item(result, port) :
                        Call(getItem, result, f.Integer(port == sample.Ports - 1 ? -1 : port));
                    if (native && group != 0 && Frame.Count(group) != Lanes)
                        throw new InvalidDataException("Missing lane.");
                    for (int lane = 0; lane < Lanes; ++lane)
                    {
                        nint item = schema.WritesState ? sources[(port == 0 && sample.Destination ? input.Length : port * Lanes) + lane]
                            : native ? f.Item(group, lane) : Call(getItem, group, f.Integer(lane));
                        outputs.Add(native ? item : Call(clone, item));
                    }
                }
                return [.. outputs];
            }
            f.Invoke(graph, "output", f.Tuple(RunOne(false)));
            var compiled = compiler.Read(f, calls, module);
            if (!compiled.TensorArguments.SequenceEqual(Enumerable.Range(0, input.Length)) ||
                compiled.Region.Steps.Count(s => s.Call?.Name == schema.Name && s.Call.Overload == schema.Overload) != sample.Ports * Lanes)
                throw new InvalidDataException("Optimizer list capture changed the overload or lane order.");
            int budget = 1 << 20;
            var expected = RunOne(true).Select(t => codec.Read(f.Invoke(t, "contiguous"), ref budget)).ToArray();
            Compare(schema, input, tensors.Select(t => codec.Read(t, ref budget)).ToArray());
            Compare(schema, sample.Expected(input), expected);
            values += Compare(schema, expected, executor.Execute(compiled.Region, input, default));
            calls++;
        }
        if (calls != Count || nulls != Mutations + Destinations) throw new InvalidDataException("Incomplete optimizer coverage.");
        Console.Error.WriteLine($"PASS {calls} native PyTorch optimizer calls, {nulls} None results, {values} state values.");
    }
}
