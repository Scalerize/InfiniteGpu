using System.Globalization;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class MatrixOracle
{
    internal const int SparseIndexCount = 7;

    internal static void Run(string runtime, string model, bool quantized = false, bool sparseIndicesOnly = false,
        bool groupedOnly = false, bool logarithmsOnly = false, bool complexOnly = false, bool anyOnly = false)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var clone = scope.Attr(scope.Attr(aten, "clone"), "default");
        var create = scope.Attr(scope.Attr(aten, "new_zeros"), "default");
        var zeros = scope.Attr(scope.Attr(aten, "zeros"), "default");
        var get = scope.Attr(scope.Import("operator"), "getitem");
        var real = scope.Attr(scope.Import("builtins"), "float");
        var compiler = new FxCompiler(scope, torch);
        var cases = AtenOperations.Signatures.Select(id => AtenOperations.Resolve(id.Name, id.Overload)!)
            .Where(s => anyOnly ? AtenOperations.IsAnyDequantize(s) :
                complexOnly ? ComplexPair(s) || s.Name is "stft" or "istft" or "nuclear_norm" or
                "matrix_exp_backward" or "choose_qparams_optimized" :
                logarithmsOnly ? s.Name is "logdet" or "slogdet" :
                groupedOnly ? s.Name == "_grouped_mm" : sparseIndicesOnly ? AtenOperations.IsSparseIndex(s) :
                quantized ? IncludesQuantized(s) : Includes(s))
            .OrderBy(s => s.Signature, StringComparer.Ordinal).ToArray();
        int count = anyOnly ? 1 : complexOnly ? 35 : logarithmsOnly ? 3 : groupedOnly ? 1 : sparseIndicesOnly ? SparseIndexCount :
            quantized ? QuantizedCount : Count;
        int writes = anyOnly ? 0 : complexOnly ? 8 : logarithmsOnly ? 1 : groupedOnly ? 0 : sparseIndicesOnly ? 2 :
            quantized ? QuantizedWrites + ObserverStateWrites : Destinations;
        if (cases.Length != count || cases.Count(s => s.WritesState) != writes ||
            cases.DistinctBy(s => (s.Name, s.Overload)).Count() != count)
            throw new InvalidDataException("A signature is duplicated or missing.");
        int calls = 0, outputs = 0;
        var failures = new List<string>();
        foreach (var schema in cases)
        {
            string label = schema.Name + "." + schema.Overload;
            Console.Error.WriteLine($"Checking {label}.");
            var pure = schema.WritesState ? AtenOperations.FunctionalEquivalent(schema)! : schema;
            var sample = Example(pure);
            bool observer = AtenOperations.IsPrivateObserver(schema);
            bool destinationsRequired = schema.WritesState && (!observer || schema.Inputs[^1].Out);
            // The generated .out form invokes the functional six-result operation
            // but copies only the two explicit destinations. Unlike the native
            // mutable overloads it leaves the four caller statistics unchanged.
            FxTensor[] statistics = !observer ? [] :
                destinationsRequired ? sample.Inputs[3..] : sample.Results[2..];
            if (observer) sample = sample with { Results = sample.Results[..schema.Outputs.Length] };
            nint[] state = [];
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var symbols = sample.Inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            var op = f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
            bool affineList = AtenOperations.IsAffineList(pure);
            var pureOp = f.Attr(f.Attr(aten, pure.Name), pure.Overload.Length == 0 ? "default" : pure.Overload);
            var symbolic = Invoke(symbols, true, out _);
            nint SymbolicOutput(int i)
            {
                var item = sample.Results.Length == 1 ? symbolic :
                    f.Invoke(graph, "call_function", get, f.Tuple([symbolic, f.Integer(i)]));
                return NeedsCopy(schema) && !AtenOperations.ImmediateWidening(schema.Name).HasValue
                    ? f.Invoke(graph, "call_function", clone, f.Tuple([item])) : item;
            }
            f.Invoke(graph, "output", f.Tuple([.. Enumerable.Range(0, sample.Results.Length).Select(SymbolicOutput)]));
            var plan = compiler.Read(f, calls, module);
            var binding = FxBinding.ForExecution(plan.Region, sample.Inputs, 1 << 20, false, default);
            if (!plan.TupleResult || binding.Program.Steps.Length != sample.Results.Length * (NeedsCopy(schema) ? 2 : 1) ||
                binding.Program.Steps.Take(sample.Results.Length).Any(s => !ReferenceEquals(schema, s.Contract?.Schema)))
                throw new InvalidDataException($"Lost matrix operation {label} during FX capture.");

            var actual = executor.Execute(plan.Region, sample.Inputs, default);
            ++calls;
            if (actual.Count != sample.Results.Length) throw new InvalidDataException("Matrix result arity mismatch.");
            bool Matches(FxTensor left, FxTensor right) => schema.Name == "chalf"
                ? SameHalfComplex(left, right) : Equal(left, right);
            var inputs = sample.Inputs.Select(codec.Write).ToArray();
            var native = Invoke(inputs, false, out var destinations);
            int budget = 1 << 20;
            for (int i = 0; i < inputs.Length; ++i)
                if (!Matches(sample.Inputs[i], codec.Read(inputs[i], ref budget))) failures.Add($"{label} input {i}");
            for (int i = 0; i < statistics.Length; ++i)
                if (!Equal(statistics[i], codec.Read(state[i], ref budget))) failures.Add($"{label} statistic {i}");
            for (int i = 0; i < actual.Count; ++i)
            {
                var item = actual.Count == 1 ? native : f.Item(native, i);
                if (sample.Results[i].Type == FxElementType.Complex64) item = f.Invoke(item, "resolve_conj");
                var expected = codec.Read(f.Invoke(item, "contiguous"), ref budget);
                if (!Matches(expected, actual[i]) || !Matches(expected, sample.Results[i]))
                    failures.Add($"{label} output {i}");
                if (destinationsRequired && !Equal(expected, codec.Read(f.Invoke(destinations[i], "contiguous"), ref budget)))
                    failures.Add($"{label} destination {i}");
                ++outputs;
            }

            nint Invoke(nint[] args, bool expression, out nint[] buffers, bool seed = false)
            {
                var keywords = f.Own(Api.PyDict_New());
                var call = seed ? pure : schema;
                if (observer)
                {
                    args = [.. args];
                    for (int i = 3; i < args.Length; ++i)
                        args[i] = Call(clone, f.Tuple([args[i]]), f.Own(Api.PyDict_New()));
                    if (!expression) state = args[3..];
                }
                nint prior = call.WritesState && SeedWithOperation(pure) ? Invoke(args, expression, out _, true) : 0;
                if (!expression && prior != 0)
                {
                    // A matching private allocation initially contains the right answer.
                    // Poison only the independent native destination, preserving every
                    // scale and zero point, so a no-op write cannot pass the comparison.
                    nint[] different = new nint[sample.Results.Length];
                    for (int i = 0; i < different.Length; ++i)
                    {
                        var tensor = sample.Results[i];
                        byte[] bytes = (byte[])tensor.Data.Clone();
                        if (tensor.Type == FxElementType.Float32)
                            BitConverter.GetBytes(13.125f).CopyTo(bytes, 0);
                        else bytes[^1] ^= 1;
                        var changed = tensor with { Data = bytes };
                        if (Equal(tensor, changed)) throw new InvalidDataException("A native overwrite would not be observable.");
                        different[i] = codec.Write(changed);
                    }
                    prior = affineList ? f.Call(f.Attr(f.Import("builtins"), "list"), f.Tuple(different)) : different[0];
                }
                buffers = !call.WritesState || !destinationsRequired ? [] :
                    prior != 0 && !affineList ? [prior] : new nint[sample.Results.Length];
                for (int i = 0; prior == 0 && i < buffers.Length; ++i)
                {
                    var item = sample.Results[i];
                    var options = f.Own(Api.PyDict_New());
                    Set(options, "dtype", f.Attr(torch, item.Type switch
                    {
                        FxElementType.Float32 => "float32",
                        FxElementType.Float64 => "float64",
                        FxElementType.Bool => "bool",
                        FxElementType.Int64 => "int64",
                        FxElementType.Int32 => "int32",
                        FxElementType.Complex64 => "complex64",
                        _ => throw new InvalidDataException("Unsupported destination type.")
                    }));
                    var shape = f.Tuple([.. item.Shape.Select(f.Integer)]);
                    buffers[i] = args.Length == 0 ? Call(zeros, f.Tuple([shape]), options) :
                        Call(create, f.Tuple([args[0], shape]), options);
                }
                int source = 0, target = 0;
                nint first = args.Length == 0 ? 0 : args[0];
                if (pure.Name == "_weight_int4pack_mm_for_cpu")
                {
                    var pack = f.Attr(f.Attr(aten, "_convert_weight_to_int4pack_for_cpu"), "default");
                    args = [args[0], Call(pack, f.Tuple([args[1], f.Integer(2)]), f.Own(Api.PyDict_New())), args[2]];
                }
                if (AtenOperations.IsAnyDequantize(call))
                    first = f.Call(f.Attr(f.Import("builtins"), "list"), f.Tuple(args));
                foreach (var port in call.Inputs)
                {
                    if (port.Out && affineList)
                    {
                        Set(keywords, port.Name, prior);
                        if (!expression)
                            for (int i = 0; i < buffers.Length; ++i) buffers[i] = f.Item(prior, i);
                    }
                    else if (port.Out) Set(keywords, port.Name, buffers[target++]);
                    else if (port.List && AtenOperations.IsSparseIndex(pure))
                    {
                        if (port.Name != "offsets" || source != 1) throw new InvalidDataException();
                        Set(keywords, port.Name, f.Call(f.Attr(f.Import("builtins"), "list"), f.Tuple([args[source++]])));
                    }
                    else if (port.List && affineList)
                    {
                        source = sample.Results.Length;
                        first = f.Call(f.Attr(f.Import("builtins"), "list"), f.Tuple(args[..source]));
                    }
                    else if (source < args.Length)
                    {
                        if (source != 0) Set(keywords, port.Name, args[source]);
                        ++source;
                    }
                }
                foreach (var attribute in sample.Arguments.Values)
                    Set(keywords, attribute.Name, attribute switch
                    {
                        AtenComplex pair => f.Own(Api.PyComplex_FromDoubles(pair.Real, pair.Imaginary)),
                        AtenInteger integer => f.Integer(checked((int)integer.Value)),
                        AtenNumber number => f.Call(real, f.String(number.Value.ToString("R", CultureInfo.InvariantCulture))),
                        AtenText text => f.String(text.Value),
                        AtenIntegers list => f.Tuple([.. list.Values.Select(item => f.Integer(checked((int)item)))]),
                        AtenFlag flag => f.Boolean(flag.Value),
                        AtenType { Value: ScalarType.Float16 } => f.Attr(torch, "float16"),
                        AtenType { Value: ScalarType.Float32 } => f.Attr(torch, "float32"),
                        AtenType { Value: ScalarType.Int8 } => f.Attr(torch, "qint8"),
                        AtenType { Value: ScalarType.UInt8 } => f.Attr(torch, "quint8"),
                        _ => throw new InvalidDataException("Unknown matrix attribute.")
                    });
                var invoked = Call(seed ? pureOp : op, args.Length == 0 ? f.Tuple([]) : f.Tuple([first]), keywords);
                if (AtenOperations.ImmediateWidening(call.Name) is { } widened)
                {
                    var options = f.Own(Api.PyDict_New());
                    Set(options, "dtype", f.Attr(torch, widened == ScalarType.Complex64 ? "complex64" : "float32"));
                    return Call(f.Attr(f.Attr(aten, "_to_copy"), "default"), f.Tuple([invoked]), options);
                }
                return affineList && call.WritesState ? prior : invoked;

                nint Call(nint fn, nint parameters, nint options) => expression ?
                    f.Invoke(graph, "call_function", fn, parameters, options) : f.Own(Api.PyObject_Call(fn, parameters, options));

                static void Set(nint dict, string key, nint value)
                {
                    if (Api.PyDict_SetItemString(dict, key, value) != 0) throw Frame.Failed();
                }
            }
        }
        if (failures.Count != 0) throw new InvalidDataException(string.Join(", ", failures));
        string group = groupedOnly ? "grouped matrix" : sparseIndicesOnly ? "sparse index" :
            quantized ? "quantization" : "matrix, Fourier and sparse index";
        Console.Error.WriteLine($"PASS {calls} exact {group} signatures, {writes} private writes, {outputs} outputs vs native PyTorch and independent fixtures.");
    }

    private static bool Equal(FxTensor expected, FxTensor actual)
    {
        if (expected.Type != actual.Type || expected.ChannelAxis != actual.ChannelAxis || !expected.Shape.AsSpan().SequenceEqual(actual.Shape) ||
            expected.Data.Length != actual.Data.Length) return false;
        if (expected.Type is not (FxElementType.Float32 or FxElementType.Complex64))
            return expected.Data.AsSpan().SequenceEqual(actual.Data);
        var x = MemoryMarshal.Cast<byte, float>(expected.Data);
        var y = MemoryMarshal.Cast<byte, float>(actual.Data);
        for (int i = 0; i < x.Length; ++i)
            if (!float.IsFinite(x[i]) || !float.IsFinite(y[i]) || Math.Abs(x[i] - y[i]) > 1e-5 * Math.Max(1, Math.Abs(x[i])))
                return false;
        return true;
    }
}
