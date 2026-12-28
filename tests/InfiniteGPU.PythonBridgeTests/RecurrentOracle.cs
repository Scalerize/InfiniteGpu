using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class RecurrentOracle
{
    internal const int Count = 104;
    private const int Budget = 1 << 20;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var fixture = new Fixture(schema, true, 1, false, false);
        var inputs = fixture.Inputs;
        foreach (var t in inputs.Where(t => t.Type == FxElementType.Float32)) Array.Clear(t.Data);
        var call = new FxAtenCall(schema.Name, schema.Overload, [.. Enumerable.Range(0, inputs.Count)], fixture.Options());
        var steps = Enumerable.Range(0, schema.Outputs.Length)
            .Select(i => new FxStep(FxOp.Aten, 0, Call: call with { Output = i })).ToArray();
        var region = new FxRegion(0, inputs.Count, steps, [.. Enumerable.Range(inputs.Count, steps.Length)]);
        CheckPlan(region, fixture);
        var actual = new FxRegionExecutor(runtime, default, Budget).Execute(region, inputs, default);
        if (actual.Count != steps.Length || actual.Any(t => t.Type != FxElementType.Float32 ||
            MemoryMarshal.Cast<byte, float>(t.Data).ContainsAnyExcept(0)))
            throw new InvalidDataException("A zero recurrent state changed without input or weights.");
    }

    private static void CheckPlan(FxRegion region, Fixture fixture)
    {
        var binding = FxBinding.ForExecution(region, fixture.Inputs, Budget, false, default);
        if (binding.Program.Steps.Length != fixture.Schema.Outputs.Length ||
            binding.Program.Steps.Any(s => s.Operation is not RecurrentLayer layer ||
                layer.HalfWeights != AtenOperations.IsQuantizedLayer(fixture.Schema.Name)) ||
            binding.Program.Steps.Any(s => !ReferenceEquals(s.Contract?.Schema, fixture.Schema)) ||
            Enumerable.Range(1, binding.Program.Steps.Length - 1).Any(i => !binding.Program.SharesRecurrent(i)))
            throw new InvalidDataException("Recurrent projections lost their input or layer identity.");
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
        int calls = 0, elements = 0;
        float error = 0;
        foreach (string op in new[] { "rnn_relu", "rnn_tanh", "gru", "lstm" })
        foreach (bool bias in new[] { false, true })
        {
            Verify(new(AtenOperations.Resolve(op + "_cell", "")!, bias, 1, false, false));
            foreach (int layers in new[] { 1, 2 })
            foreach (bool both in new[] { false, true })
            {
                Verify(new(AtenOperations.Resolve(op, "input")!, bias, layers, both, false));
                Verify(new(AtenOperations.Resolve(op, "input")!, bias, layers, both, true));
                Verify(new(AtenOperations.Resolve(op, "data")!, bias, layers, both, false));
            }
        }
        if (calls != Count) throw new InvalidDataException("Missing recurrent case.");
        Console.Error.WriteLine($"PASS {calls} FX/IPC recurrent calls, {elements} FP32 values, maximum error {error:R} vs PyTorch.");

        void Verify(Fixture test)
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var schema = test.Schema;
            int arity = schema.Outputs.Length;
            var target = f.Attr(f.Attr(aten, schema.Name), schema.Overload == "" ? "default" : schema.Overload);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var slots = test.Inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            var node = f.Invoke(graph, "call_function", target, test.Arguments(f, slots));
            var get = f.Attr(f.Import("operator"), "getitem");
            nint Port(int index) => f.Invoke(graph, "call_function", get, f.Tuple([node, f.Integer(index)]));
            var output = arity == 1 ? node :
                f.Tuple([.. Enumerable.Range(0, arity).Select(i => Port(i == arity - 1 ? -1 : i))]);
            f.Invoke(graph, "output", output);
            var plan = compiler.Read(f, calls, module);
            CheckPlan(plan.Region, test);
            var native = f.Own(Api.PyObject_Call(target, test.Arguments(f, [.. test.Inputs.Select(codec.Write)]), 0));
            var actual = executor.Execute(plan.Region, test.Inputs, default);
            if (actual.Count != arity || arity > 1 && Frame.Count(native) != arity)
                throw new InvalidDataException("Missing recurrent states.");
            int budget = Budget;
            for (int port = 0; port < arity; port++)
            {
                var value = arity == 1 ? native : f.Item(native, port);
                var expected = codec.Read(f.Invoke(value, "contiguous"), ref budget);
                if (expected.Type != actual[port].Type || !expected.Shape.SequenceEqual(actual[port].Shape))
                    throw new InvalidDataException($"Recurrent case {calls}, shape mismatch at {port}.");
                var reference = MemoryMarshal.Cast<byte, float>(expected.Data);
                var computed = MemoryMarshal.Cast<byte, float>(actual[port].Data);
                for (int i = 0; i < reference.Length; i++)
                {
                    error = Math.Max(error, Math.Abs(reference[i] - computed[i]));
                    if (!(error <= 5e-6f))
                        throw new InvalidDataException($"Recurrent case {calls}, output {port}, element {i}, expected " +
                            $"{reference[i]:R}, received {computed[i]:R}.");
                }
                elements += reference.Length;
            }
            calls++;
        }
    }

    internal sealed record Fixture(LibrarySchema Schema, bool Bias, int Layers, bool Both, bool BatchFirst)
    {
        private bool Packed => Schema.Overload == "data";
        private bool Cell => Schema.Overload == "";
        private bool Lstm => Schema.Name is "lstm" or "lstm_cell" or "quantized_lstm";
        internal List<FxTensor> Inputs { get; } = Build(Schema, Bias, Layers, Both, BatchFirst);

        internal AtenArguments Options()
        {
            if (Cell) return new();
            List<AtenArgument> args = [new AtenFlag("has_biases", Bias), new AtenInteger("num_layers", Layers),
                new AtenNumber("dropout", 0), new AtenFlag("train", false), new AtenFlag("bidirectional", Both)];
            if (!Packed) args.Add(new AtenFlag("batch_first", BatchFirst));
            if (AtenOperations.IsQuantizedLayer(Schema.Name))
            {
                args.Add(new AtenText("params",AtenOperations.LayerPackFormat));
                if (Lstm) args.Add(new AtenType("dtype",ScalarType.Float16));
            }
            return new([.. args]);
        }

        internal nint Arguments(Frame f, nint[] tensors, nint[]? packedParameters = null)
        {
            List<nint> parameters = [tensors[0]];
            if (Packed) parameters.Add(tensors[1]);
            int state = parameters.Count;
            parameters.Add(Lstm ? f.Tuple([tensors[state], tensors[state + 1]]) : tensors[state]);
            var matrices = tensors[(state + (Lstm ? 2 : 1))..];
            if (Cell) parameters.AddRange(matrices);
            else
            {
                parameters.Add(f.Tuple(packedParameters ?? matrices));
                parameters.Add(f.Boolean(Bias));
                parameters.Add(f.Integer(Layers));
                parameters.Add(f.Invoke(f.Import("builtins"), "float", f.String("0.0")));
                parameters.Add(f.Boolean(false));
                parameters.Add(f.Boolean(Both));
                if (!Packed) parameters.Add(f.Boolean(BatchFirst));
            }
            return f.Tuple([.. parameters]);
        }

        private static List<FxTensor> Build(LibrarySchema schema, bool bias, int layers, bool both, bool batchFirst)
        {
            var kind = AtenOperations.Kind(schema)!.Value;
            const int features = 3, width = 2, batch = 3, steps = 4;
            int gates = RecurrentLayer.GateCount(kind), directions = both ? 2 : 1;
            var inputs = new List<FxTensor>();
            bool cell = schema.Overload == "";
            if (schema.Overload == "data")
            {
                Add([8, features]);
                inputs.Add(new(FxElementType.Int64, [4], MemoryMarshal.AsBytes(new long[] { 3, 2, 2, 1 }.AsSpan()).ToArray()));
            }
            else Add(cell ? [batch, features] : batchFirst ? [batch, steps, features] : [steps, batch, features]);
            int[] state = cell ? [batch, width] : [directions * layers, batch, width];
            Add(state);
            if (kind == OperationKind.LSTM) Add(state);
            for (int i = 0; i < layers; ++i)
            for (int d = 0; d < directions; ++d)
            {
                Add([gates * width, i == 0 ? features : directions * width]);
                Add([gates * width, width]);
                if (!bias) continue;
                Add([gates * width]);
                Add([gates * width]);
            }
            return inputs;

            void Add(int[] shape)
            {
                var values = new float[shape.Aggregate(1, (a, b) => a * b)];
                for (int i = 0; i < values.Length; ++i)
                    values[i] = ((17 * i + 13 * inputs.Count + 11) % 31 - 15) / 32f;
                inputs.Add(new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray()));
            }
        }
    }
}
