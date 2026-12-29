using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class ArithmeticOracle
{
    internal const int BoundaryCount = 46 + 6;
    internal const int Count = 81 + 34 + 46;
    internal const int PrivateWrites = 14 + 2 + 4 + 1 + 2;
    internal const int OutputWrites = 33 + 11 + 36 + 3 + 3 + 2 + 3 + 1 + 2 + 2;
    internal const int SegmentCalls = 4 * 5 + 4;
    internal enum Group { Regular, Boundaries, Coordinates, Segments, DenseViews, Precision, PrivateSelections, QuantilePaths, EmbeddingWrite }
    internal const int PrivateSelectionCalls = 6;
    private const int Width = 37; // 512-bit, 256-bit and NEON paths all leave a tail.

    internal static bool Includes(LibrarySchema schema) =>
        // XorReductionOracle verifies both hash_tensor overloads with a UInt64 result.
        AtenOperations.Kind(schema) is { } kind && kind != OperationKind.ReduceXor && !AtenOperations.IsMap(schema) &&
        schema.Name != AtenOperations.FusedDropout && !TupleWriteOracle.IncludesObjective(schema) &&
        (SpecialArithmetic.Supports(kind) || TensorSeries.Supports(kind) || IsFactory(schema) ||
            AtenOperations.IsCoordinateList(schema) || IsPrivateSelection(schema) ||
            IsRowOperation(schema) || IsDenseView(schema) || IsPrecision(schema));

    private static bool IsRowOperation(LibrarySchema schema) => schema.Name is
        "segment_reduce" or "_segment_reduce_backward" or "embedding_renorm" or "embedding_renorm_" or "_no_grad_embedding_renorm_" or
        "masked_select_backward";

    private sealed record Case(FxTensor[] Inputs, FxRegion Graph, FxTensor Expected);

    private static Case Sample(LibrarySchema schema, bool varied)
    {
        var kind = AtenOperations.Kind(schema)!.Value;
        if (IsFactory(schema)) return SampleFactory(schema);
        if (IsPrivateSelection(schema)) return MaskedCoordinates(schema);
        if (IsDenseView(schema)) return DenseViewSample(schema);
        if (IsPrecision(schema)) return PrecisionSample(schema);
        if (AtenOperations.IsCoordinateList(schema)) return CoordinateSample(schema);
        if (TensorSeries.Supports(kind) || IsRowOperation(schema)) return SeriesCase(schema, kind);
        (double x, double y, double z, double expected) = kind switch
        {
            OperationKind.Atan2 => (-1d, 1d, 0d, -.25 * Math.PI),
            OperationKind.CopySign => (1, -3, 0, -1),
            OperationKind.NextAfter => (1, 2, 0, MathF.BitIncrement(1)),
            OperationKind.Ldexp => (1, -2, 0, .25),
            OperationKind.SignBit => (-1, 0, 0, 1),
            OperationKind.IsClose => (1, 1, 0, 1),
            OperationKind.Gcd => (12, 18, 0, 6),
            OperationKind.Lcm => (12, 18, 0, 36),
            OperationKind.Digamma => (1, 0, 0, -.5772156649015329),
            OperationKind.PolyGamma => (1, 0, 0, Math.PI * Math.PI / 6),
            OperationKind.LogGamma => (3, 0, 0, Math.Log(2)),
            OperationKind.MvLogGamma => (2, 0, 0, Math.Log(Math.PI / 2)),
            OperationKind.GammaGradient => (1,.5,0,.806979116825318),
            OperationKind.DirichletGradient => (.25,1,2,Math.Log(4)/3),
            OperationKind.GammaP => (1, 2, 0, 1 - Math.Exp(-2)),
            OperationKind.GammaQ => (1, 2, 0, Math.Exp(-2)),
            OperationKind.HurwitzZeta => (2, 1, 0, Math.PI * Math.PI / 6),
            OperationKind.AiryAi => (1, 0, 0, .13529241631288142),
            OperationKind.BesselJ0 => (1, 0, 0, .7651976865579666),
            OperationKind.BesselJ1 => (1, 0, 0, .4400505857449335),
            OperationKind.BesselY0 => (1, 0, 0, .08825696421567696),
            OperationKind.BesselY1 => (1, 0, 0, -.7812128213002887),
            OperationKind.SphericalBesselJ0 => (1, 0, 0, Math.Sin(1)),
            OperationKind.LogSigmoidGradient => (2, -1, .5, 4.0 / 3),
            OperationKind.LogitGradient => (1, .5, 0, 4),
            _ => throw new InvalidDataException("Missing arithmetic case.")
        };

        bool scalarFirst = schema.Overload.StartsWith("self_scalar", StringComparison.Ordinal);
        bool output = schema.Inputs[^1].Out;
        int n = schema.Inputs.Length - (output ? 1 : 0);
        var inputs = new FxTensor[n];
        bool integer = kind is OperationKind.Gcd or OperationKind.Lcm;
        for (int i = 0; i < n; ++i)
        {
            bool longs = integer || kind == OperationKind.Ldexp && i == 1;
            double seed = i switch { 0 when !scalarFirst => x, 2 => z, _ => y };
            var sequence = Enumerable.Range(0, Width).Select(j => varied ? Value(kind, scalarFirst ? 1 : i, j) : seed);
            inputs[i] = Tensor(longs ? FxElementType.Int64 : FxElementType.Float32, sequence.ToArray());
        }
        var attrs = kind switch
        {
            OperationKind.MvLogGamma => new AtenArguments(new AtenInteger("p", 2)),
            OperationKind.PolyGamma => new AtenArguments(new AtenInteger("n", 1)),
            _ when scalarFirst => new AtenArguments(new AtenInteger("self", (long)x)),
            _ when schema.Overload.StartsWith("other_scalar", StringComparison.Ordinal) ||
                schema.Overload.StartsWith("Scalar", StringComparison.Ordinal) =>
                    new AtenArguments(new AtenInteger("other", (long)y)),
            _ => new AtenArguments()
        };
        var steps = new List<FxStep>();
        var slots = Enumerable.Range(0, n).ToList();
        if (schema.WritesState)
        {
            string allocator = kind == OperationKind.SignBit ? "isposinf" : "clone";
            steps.Add(new(FxOp.Aten, 0, Call: new(allocator, "", [0], new())));
            if (output) slots.Add(n);
            else slots[0] = n;
        }
        steps.Add(new(FxOp.Aten, slots[0], Call: new(schema.Name, schema.Overload, [.. slots], attrs)));
        int last = n + steps.Count - 1;
        if (schema.WritesState)
        {
            steps.Add(new(FxOp.Aten, last, Call: new("clone", "", [last], new())));
            ++last;
        }
        var type = integer ? FxElementType.Int64 : kind is OperationKind.IsClose or OperationKind.SignBit
            ? FxElementType.Bool : FxElementType.Float32;
        return new(inputs, new(0, n, steps, [last]), Tensor(type, [.. Enumerable.Repeat(expected, Width)]));
    }

    private static FxTensor Tensor(FxElementType type, double[] values)
    {
        byte[] bytes = type switch
        {
            FxElementType.Int64 => MemoryMarshal.AsBytes(Array.ConvertAll(values, x => (long)x).AsSpan()).ToArray(),
            FxElementType.Bool => Array.ConvertAll(values, x => (byte)x),
            _ => MemoryMarshal.AsBytes(Array.ConvertAll(values, x => (float)x).AsSpan()).ToArray()
        };
        return new(type, [values.Length], bytes);
    }

    private static double Value(OperationKind kind, int port, int i)
    {
        ReadOnlySpan<double> points = [-30, -14, -8, -5.5, -2.25, -.25, -.0, 0, .001, .5, 1, 1.75, 4, 7, 9.5,
            11.99, 12, 17, 26, 39, 45, 80, 95, 140, 180, 256, 511, 1e-10, double.PositiveInfinity,
            double.NegativeInfinity, double.NaN, -double.NaN, -.00002, 2, 3, 4, -1];
        return kind switch
        {
            OperationKind.Gcd or OperationKind.Lcm => port == 0 ? 6 * (i - 8) : 9 * (20 - i),
            OperationKind.Ldexp when port == 1 => i - 16,
            OperationKind.MvLogGamma => 1.125 + i * .12,
            OperationKind.PolyGamma => i == 0 ? -.125 : i * .25 + .125,
            OperationKind.GammaGradient => port == 0 ? .25 + i / 8d : (i+1) / 64d,
            OperationKind.DirichletGradient => port switch
            {
                0 => (i % 16 + 1) / 64d,
                1 => .25 + (i % 11) / 8d,
                _ => .75 + (i % 11) / 8d + (i % 7) / 4d
            },
            OperationKind.GammaP or OperationKind.GammaQ => port == 0 ? i * .125 + .5 : i * .0625,
            OperationKind.HurwitzZeta => port == 0 ? i * .0625 + 2.25 : i * .25 + .5,
            OperationKind.LogitGradient => port == 0 ? i % 4 - 1 : (i - 2) / 32.0,
            OperationKind.LogSigmoidGradient => port switch { 0 => i % 5 - 2, 1 => i - 15, _ => Math.Exp(-Math.Abs(i - 15)) },
            OperationKind.IsClose when port == 1 => i % 2 == 0 ? points[i] : points[i] + .00001,
            _ => points[(i + 11 * port) % points.Length]
        };
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var sample = Sample(schema, false);
        var executor = new FxRegionExecutor(runtime, default, 1 << 20);
        Verify(schema, sample.Expected, executor.Execute(sample.Graph, sample.Inputs, default).Single());
    }

    private static void Verify(LibrarySchema schema, FxTensor expected, FxTensor actual)
    {
        if (actual.Type != expected.Type || !actual.Shape.AsSpan().SequenceEqual(expected.Shape))
            throw new InvalidDataException($"Arithmetic result type mismatch for {schema.Signature}.");
        if (expected.Data.AsSpan().SequenceEqual(actual.Data)) return;
        if (expected.Type == FxElementType.Float64)
        {
            CompareDoubles(schema, expected.Data, actual.Data);
            return;
        }
        if (expected.Type != FxElementType.Float32) throw new InvalidDataException($"Integer or predicate mismatch for {schema.Signature}.");
        bool exact = AtenOperations.Kind(schema) is OperationKind.CopySign or OperationKind.NextAfter or OperationKind.Ldexp;
        var a = MemoryMarshal.Cast<byte, float>(expected.Data);
        var b = MemoryMarshal.Cast<byte, float>(actual.Data);
        for (int i = 0; i < a.Length; ++i)
        {
            if (float.IsNaN(a[i]) && float.IsNaN(b[i])) continue;
            if (BitConverter.SingleToUInt32Bits(a[i]) == BitConverter.SingleToUInt32Bits(b[i])) continue;
            if (exact || !float.IsFinite(a[i]) || !float.IsFinite(b[i]) ||
                MathF.Abs(a[i] - b[i]) > 5e-6f + 3e-5f * MathF.Abs(a[i]))
                throw new InvalidDataException($"Arithmetic mismatch for {schema.Signature} at {i}: {a[i]} vs {b[i]}.");
        }
    }

    internal static void SetKeywords(Frame f, nint torch, nint kwargs, FxAtenCall call)
    {
        foreach (var param in call.Arguments.Values)
        {
            nint value = param switch
            {
                AtenInteger scalar => f.Integer(checked((int)scalar.Value)),
                AtenIntegers list => f.Tuple(list.Values.Select(v => f.Integer(checked((int)v))).ToArray()),
                AtenNone => f.Attr(f.Import("builtins"), "None"),
                AtenType { Value: ScalarType.Float32 } => f.Attr(torch, "float32"),
                AtenType { Value: ScalarType.Int32 } => f.Attr(torch, "int32"),
                AtenType { Value: ScalarType.Int64 } => f.Attr(torch, "int64"),
                AtenFlag flag => f.Boolean(flag.Value),
                AtenText { Name: "memory_format", Value: "contiguous_format" } => f.Attr(torch, "contiguous_format"),
                AtenText text => f.String(text.Value),
                AtenNumber real => f.Invoke(f.Import("builtins"), "float",
                    f.String(real.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture))),
                _ => throw new InvalidDataException("Unexpected arithmetic argument.")
            };
            if (Api.PyDict_SetItemString(kwargs, param.Name, value) != 0) throw Frame.Failed();
        }
    }

    internal static void Run(string runtime, string model, Group group = Group.Regular)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var compiler = new FxCompiler(scope, torch);
        int calls = 0, values = 0;
        var failures = new List<string>();
        foreach (var schema in AtenOperations.Signatures.Select(id => AtenOperations.Resolve(id.Name, id.Overload)!)
            .Where(Includes).Where(s => group switch
            {
                Group.Boundaries => IsFactory(s) && !IsPrivateSelection(s) ||
                    s.Name is "special_airy_ai" or "special_spherical_bessel_j0" or "_masked_scale",
                Group.QuantilePaths => s.Name is "_standard_gamma_grad" or "_dirichlet_grad",
                Group.Coordinates => AtenOperations.IsCoordinateList(s),
                Group.PrivateSelections => IsPrivateSelection(s),
                Group.EmbeddingWrite => s.Name == "_no_grad_embedding_renorm_",
                Group.Segments => IsRowOperation(s) && s.Name != "_no_grad_embedding_renorm_",
                Group.DenseViews => IsDenseView(s),
                Group.Precision => IsPrecision(s),
                _ => s.Name is not ("_standard_gamma_grad" or "_dirichlet_grad") &&
                     !IsPrivateSelection(s) && !AtenOperations.IsCoordinateList(s) &&
                     !IsRowOperation(s) && !IsDenseView(s) && !IsPrecision(s)
            })
            .OrderBy(s => s.Signature, StringComparer.Ordinal))
        foreach (var method in RowMethods(schema))
        {
            try { Compare(schema, method); }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or NotSupportedException)
            {
                failures.Add($"{schema.Name}.{schema.Overload} {method} {ex.Message}");
            }
        }
        if (failures.Count != 0) throw new InvalidDataException(string.Join(Environment.NewLine, failures));
        int required = group switch
        {
            Group.EmbeddingWrite => 1,
            Group.QuantilePaths => 4,
            Group.Coordinates => CoordinateCalls,
            Group.PrivateSelections => PrivateSelectionCalls,
            Group.Segments => SegmentCalls,
            Group.DenseViews => DenseViewCalls,
            Group.Precision => PrecisionCalls,
            Group.Boundaries => BoundaryCount,
            _ => Count
        };
        if (calls != required) throw new InvalidDataException($"Expected {required} arithmetic checks, got {calls}.");
        if (group is Group.Coordinates or Group.Segments or Group.DenseViews or Group.Precision or Group.PrivateSelections or
            Group.QuantilePaths or Group.EmbeddingWrite)
        {
            Console.Error.WriteLine($"PASS {group}, {calls} direct FX/IPC calls, {values} values vs PyTorch.");
            return;
        }
        Console.Error.WriteLine($"PASS {calls - 2} direct ATen calls + 2 masked-scale CPU decompositions " +
            $"(CUDA unavailable), {values} values vs PyTorch.");

        void Compare(LibrarySchema schema, string method)
        {
            using var f = new Frame();
            var sample = group == Group.Segments ? SeriesCase(schema, AtenOperations.Kind(schema)!.Value, method)
                : Sample(schema, true);
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var nodes = sample.Inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToList();
            var tensors = sample.Inputs.Select(codec.Write).ToList();
            foreach (var step in sample.Graph.Steps)
            {
                var call = step.Call!;
                var source = call.Resolve();
                var packet = f.Attr(aten,source.Name);
                var function = source.Name == "_no_grad_embedding_renorm_" ? packet :
                    f.Attr(packet, source.Overload == "" ? "default" : source.Overload);
                nint Invoke(List<nint> values, bool symbolic)
                {
                    if (!symbolic && source.Name == "_masked_scale")
                    {
                        // PyTorch 2.10.0 registers _masked_scale only on CUDA, with a byte mask.
                        // Match aten/src/ATen/native/cuda/Dropout.cu without asserting CUDA execution.
                        var mask = f.Invoke(values[call.Slots[1]], "float");
                        var product = f.Invoke(torch, "mul", mask, values[call.Slots[0]]);
                        var scaled = f.Invoke(torch, "mul", product, f.Invoke(f.Import("builtins"), "float", f.String("0.5")));
                        Console.Error.WriteLine($"REFERENCE {source.Signature}: two PyTorch CPU multiplies, CUDA unavailable.");
                        return source.WritesState ? f.Invoke(values[call.Slots[^1]], "copy_", scaled) : scaled;
                    }
                    var args = f.Tuple([]);
                    var kwargs = f.Own(Api.PyDict_New());
                    int column = AtenOperations.IsCoordinateList(source) ? 1 :
                        source.Name is "_unsafe_masked_index" or "_unsafe_masked_index_put_accumulate" ? 2 : -1;
                    int extra = column != -1 ? call.Slots.Length - source.Inputs.Length : 0;
                    for (int i = 0; i < call.Slots.Length; ++i)
                    {
                        var port = i == call.Slots.Length - 1 && source.Inputs[^1].Out
                            ? source.Inputs[^1] : source.Inputs[i > column ? i - extra : i];
                        nint operand = values[call.Slots[i]];
                        if (port.List && i == column)
                        {
                            operand = f.Tuple([.. call.Slots[i..(i + extra + 1)].Select(index => values[index])]);
                            i += extra;
                        }
                        if (Api.PyDict_SetItemString(kwargs, port.Name, operand) != 0) throw Frame.Failed();
                    }
                    SetKeywords(f, torch, kwargs, call);
                    return symbolic ? f.Invoke(graph, "call_function", function, args, kwargs)
                        : f.Own(Api.PyObject_Call(function, args, kwargs));
                }
                nodes.Add(Invoke(nodes, true));
                tensors.Add(Invoke(tensors, false));
            }
            f.Invoke(graph, "output", nodes[^1]);
            var compiled = compiler.Read(f, calls, module);
            if (!compiled.Region.Steps.Any(s => s.Call?.Name == schema.Name && s.Call.Overload == schema.Overload))
                throw new InvalidDataException("Lost the selected arithmetic overload.");
            int budget = 8192;
            var expected = codec.Read(tensors[^1], ref budget);
            var actual = executor.Execute(compiled.Region, sample.Inputs, default).Single();
            calls++;
            values += actual.Shape.Aggregate(1, (a, b) => checked(a * b));
            Verify(schema, expected, actual);
        }
    }
}
