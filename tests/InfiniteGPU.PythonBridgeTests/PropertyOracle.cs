using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class PropertyOracle
{
    private const int Cases = 91;

    private static LibrarySchema[] Schemas()
    {
        var schemas = AtenOperations.PropertySignatures.OrderBy(pair => pair.Name, StringComparer.Ordinal)
            .ThenBy(pair => pair.Overload, StringComparer.Ordinal)
            .Select(pair => AtenOperations.Resolve(pair.Name, pair.Overload) ??
                throw new InvalidDataException("A tensor property is missing.")).ToArray();
        if (schemas.Length != Cases) throw new InvalidDataException("Incomplete tensor property inventory.");
        return schemas;
    }

    internal static void Contracts()
    {
        var data = new TensorMetadata(new(ScalarType.Float32, [2, 3]), [3, 1], 2);
        var coo = TensorMetadata.Coordinate(new(ScalarType.Float32, [2, 3, 4]), [2, 5], [5, 4]);
        var quantized = new TensorMetadata(new(ScalarType.Int8, [2, 3], true), [3, 1], 0,
            false, new AffineParameters(.125, -13, true));
        var other = new TensorMetadata(new(ScalarType.Int32, [2, 3]), [1, 2], 0);
        var channel = new TensorMetadata(new(ScalarType.Int8, [2, 3], true, 1), [3, 1], 0);
        var evidence = new SignatureEvidence();
        foreach (var schema in Schemas())
        {
            evidence.Verify(schema, () =>
            {
                var operation = AtenOperations.PropertyKind(schema) ?? throw new InvalidDataException(schema.Signature);
                if (operation == TensorProperty.CompressedAllocation)
                {
                    CompressedOracle.Check(evidence, schema);
                    return;
                }
                if (TensorPredicates.ProjectsScalars(operation))
                {
                    ScalarProjection(evidence, schema, operation);
                    return;
                }
                if (IsStatus(operation))
                {
                    StatusContract(evidence, schema, operation);
                    return;
                }
                if (TensorAssertions.Handles(operation))
                {
                    CheckAssertion(evidence, schema, operation);
                    return;
                }
                if (operation is TensorProperty.RaggedAxis or TensorProperty.CachedMinimumShape or TensorProperty.CachedMaximumShape)
                {
                    CheckAxis(evidence, schema);
                    return;
                }
                if (TensorPredicates.Handles(operation))
                {
                    PredicateContract(evidence, schema, operation);
                    return;
                }
                if (InspectsValue(operation))
                {
                    InspectContract(evidence, schema, operation);
                    return;
                }
                bool second = schema.Inputs.Length == 2;
                var descriptor = operation switch
                {
                    TensorProperty.QuantizationScale or TensorProperty.QuantizationZeroPoint => quantized,
                    TensorProperty.QuantizationScheme or TensorProperty.ChannelAxis => channel,
                    TensorProperty.DenseAxes or TensorProperty.SparseAxes or TensorProperty.CooDenseAxes or
                        TensorProperty.CooSparseAxes or TensorProperty.StoredEntries => coo,
                    _ => data
                };
                var value = descriptor.Read(operation, schema.Overload == "int" ? -1 : null, other: second ? other : null);
                bool ok = operation switch
                {
                    TensorProperty.QuantizationScale => value.Scalar == new ScalarValue(.125),
                    TensorProperty.QuantizationZeroPoint => value.Scalar == new ScalarValue(-13L),
                    TensorProperty.ChannelAxis => value.Scalar == new ScalarValue(1L),
                    TensorProperty.QuantizationScheme => value.Scheme == AffineScheme.PerChannel &&
                        quantized.Read(operation).Scheme == AffineScheme.PerTensor,
                    TensorProperty.Dimensions => value.Vector.AsSpan().SequenceEqual([2L, 3]),
                    TensorProperty.Strides => value.Vector.AsSpan().SequenceEqual([3L, 1]),
                    TensorProperty.Dimension => value.Scalar == new ScalarValue(3L),
                    TensorProperty.Stride => value.Scalar == new ScalarValue(1L),
                    TensorProperty.Rank or TensorProperty.FirstDimension or TensorProperty.StorageOffset =>
                        value.Scalar == new ScalarValue(2L),
                    TensorProperty.ElementCount => value.Scalar == new ScalarValue(6L),
                    TensorProperty.ElementSize => value.Scalar == new ScalarValue(4L),
                    TensorProperty.CooDenseAxes or TensorProperty.DenseAxes => value.Scalar == new ScalarValue(1L),
                    TensorProperty.CooSparseAxes or TensorProperty.SparseAxes => value.Scalar == new ScalarValue(2L),
                    TensorProperty.StoredEntries => value.Scalar == new ScalarValue(5L),
                    TensorProperty.NonOverlappingAndDense => value.Scalar == new ScalarValue(true),
                    TensorProperty.MatchesStrides => value.Scalar == new ScalarValue(false),
                    TensorProperty.IsFloatingPoint or TensorProperty.IsSigned or TensorProperty.SameShape or
                        TensorProperty.IsContiguous => value.Scalar == new ScalarValue(true),
                    TensorProperty.IsComplex or TensorProperty.IsConjugated => value.Scalar == new ScalarValue(false),
                    _ => false
                };
                if (!ok) throw new InvalidDataException($"Incorrect tensor descriptor for {schema.Signature}.");
                evidence.Property(schema, second ? [descriptor, other] : [descriptor], value);
            });
        }
        evidence.Complete(nameof(PropertyOracle));
        Console.WriteLine($"PASS {evidence.CasesRun} ATen tensor properties with negative axes, dense and transposed layouts.");
    }

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var f = new Frame();
        var torch = f.Import("torch");
        var aten = f.Attr(f.Attr(torch, "ops"), "aten");
        var compiler = new FxCompiler(f, torch);
        var codec = new Tensors(f, torch);
        var source = codec.Write(new(FxElementType.Float32, [3, 4], new byte[48]));
        var transposed = f.Invoke(source, "transpose", f.Integer(0), f.Integer(1));
        var window = f.Invoke(source, "narrow", f.Integer(0), f.Integer(1), f.Integer(2));
        var flags = codec.Write(new(FxElementType.Bool, [3, 4], new byte[12]));
        var contiguous = f.Attr(torch, "contiguous_format");
        var empty = f.Own(Api.PyDict_New());
        int checks = 0;
        var complex = codec.Write(new(FxElementType.Complex64, [3, 4], new byte[96]));
        var conjugate = f.Invoke(complex, "conj");
        nint Quantized(double scale, int zero)
        {
            var bytes = new byte[12 + AffineParameters.PrefixBytes];
            new AffineParameters(scale, zero, true).Write(bytes);
            return codec.Write(new(FxElementType.QInt8, [3, 4], bytes));
        }
        var signed = codec.Write(new(FxElementType.Int8, [3, 4], new byte[12]));
        var affine = Quantized(.125, -13);
        var rescaled = Quantized(.25, -13);
        var shifted = Quantized(.125, 3);
        nint PerChannel(int axis)
        {
            int count = axis == 0 ? 3 : 4;
            var bytes = new byte[12 + count * AffineParameters.PrefixBytes];
            for (int i = 0; i < count; ++i)
                new AffineParameters(.125 + i, -i, true).Write(bytes.AsSpan(i * AffineParameters.PrefixBytes));
            return codec.Write(new(FxElementType.QInt8, [3, 4], bytes) { ChannelAxis = axis });
        }
        var byRow = PerChannel(0);
        var byColumn = PerChannel(1);
        var image = f.Invoke(source, "reshape", f.Tuple([f.Integer(1), f.Integer(2), f.Integer(3), f.Integer(2)]));
        var nhwc = f.Invoke(image, "permute", f.Tuple([f.Integer(0), f.Integer(3), f.Integer(1), f.Integer(2)]));
        var channelsLast = f.Attr(torch, "channels_last");
        nint Coordinate(long[] indices)
        {
            int count = indices.Length / 2;
            nint addresses = codec.Write(new(FxElementType.Int64, [2, count],
                System.Runtime.InteropServices.MemoryMarshal.AsBytes(indices.AsSpan()).ToArray()));
            nint values = codec.Write(new(FxElementType.Float32, [count, 4], new byte[count * 16]));
            return f.Invoke(torch, "sparse_coo_tensor", addresses, values,
                f.Tuple([f.Integer(2), f.Integer(3), f.Integer(4)]));
        }
        var coo = Coordinate([0, 0, 1, 1, 1, 2]);
        var fewer = Coordinate([0, 1, 1, 2]);
        var distinct = new[] { complex, conjugate, signed, affine, shifted, rescaled, byRow, byColumn, coo, fewer };
        if (distinct.Select(t => new FxArguments(f, torch, f.Tuple([t]), compiler.Scalars, default).Signature)
            .Distinct().Count() != distinct.Length)
            throw new InvalidDataException("FX descriptor cache lost quantization parameters or conjugation.");
        foreach (var tensor in new[] { source, transposed, window, flags, complex, conjugate, affine, shifted,
            rescaled, byRow, byColumn, coo, fewer, image, nhwc })
        {
            var layouts = new Dictionary<nint, TensorMetadata> { [source] = codec.Metadata(source) };
            layouts[tensor] = codec.Metadata(tensor);
            foreach (var schema in Schemas())
            {
                var operation = AtenOperations.PropertyKind(schema) ?? throw new InvalidDataException();
                if (IsStatus(operation) || TensorPredicates.ProjectsScalars(operation) ||
                    operation is TensorProperty.RaggedAxis or TensorProperty.CachedMinimumShape or TensorProperty.CachedMaximumShape or
                        TensorProperty.CompressedAllocation ||
                    TensorAssertions.Handles(operation) ||
                    InspectsValue(operation) || TensorPredicates.Handles(operation)) continue;
                bool encoded = layouts[tensor].Specification.IsAffineQuantized;
                bool channel = layouts[tensor].Specification.ChannelAxis.HasValue;
                bool eligible = layouts[tensor].IsCoo
                    ? schema.Name is "_nnz" or "_dimI" or "_dimV" or "dense_dim" or "sparse_dim"
                    : schema.Name switch
                {
                    "_nnz" or "_dimI" or "_dimV" => false,
                    "element_size" => true,
                    "qscheme" => encoded,
                    "q_per_channel_axis" => channel,
                    "q_scale" or "q_zero_point" => encoded && !channel,
                    _ => !encoded
                };
                if (!eligible) continue;
                using var scope = new Frame();
                nint function = scope.Attr(scope.Attr(aten, schema.Name), schema.Overload == "" ? "default" : schema.Overload);
                nint[] args = schema.Overload switch
                {
                    "int" => [tensor, scope.Integer(-1)],
                    _ when schema.Name == "is_strides_like_format" ||
                        schema.Name == "sym_is_contiguous" && tensor == nhwc =>
                        [tensor, tensor == image || tensor == nhwc ? channelsLast : contiguous],
                    "memory_format" => [tensor, contiguous],
                    _ => schema.Inputs.Length == 2 ? [tensor, source] : [tensor]
                };
                nint arguments = scope.Tuple(args);
                if (compiler.Properties.Identify(scope, "call_function", function, arguments, empty) != schema)
                    throw new InvalidDataException("Unregistered " + schema.Signature);
                nint reference = scope.Call(function, args);
                nint actual = compiler.Properties.Evaluate(scope, schema, function, arguments, empty, layouts);
                if (schema.Name == "qscheme")
                {
                    var method = scope.String("qscheme");
                    if (compiler.Properties.Identify(scope, "call_method", method, arguments, empty) != schema ||
                        compiler.Properties.Evaluate(scope, schema, method, arguments, empty, layouts) != scope.Invoke(tensor, "qscheme"))
                        throw new InvalidDataException("A tensor method returned the wrong quantization scheme.");
                }
                bool same = schema.Outputs[0].List
                    ? scope.Items(reference, 8).Select(Frame.Int64).SequenceEqual(scope.Items(actual, 8).Select(Frame.Int64))
                    : compiler.Scalars.Read(scope, reference) == compiler.Scalars.Read(scope, actual);
                if (!same) throw new InvalidDataException(
                    $"Mismatched {schema.Signature} for {layouts[tensor].Specification.Type}.");
                checks++;
            }
        }

        var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        var shapeGraph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        nint operand = f.Invoke(shapeGraph, "placeholder", f.String("operand"));
        nint metadata = f.Invoke(shapeGraph, "placeholder", f.String("metadata"));
        nint cardinality = f.Invoke(shapeGraph, "call_function", f.Attr(f.Attr(aten, "_nnz"), "default"), f.Tuple([metadata]));
        f.Invoke(shapeGraph, "output", f.Invoke(shapeGraph, "call_function", f.Attr(torch, "mul"), f.Tuple([operand, cardinality])));
        var shapeModule = f.Invoke(f.Import("types"), "SimpleNamespace");
        Frame.Set(shapeModule, "graph", shapeGraph);
        var shapeKey = session.BindPlan(f, shapeModule, f.Tuple([source, coo]));
        var shapePlan = session.ResolvePlan(f, f.Tuple([source, coo]), shapeKey);
        var fewerPlan = session.ResolvePlan(f, f.Tuple([source, fewer]), shapeKey);
        if (ReferenceEquals(shapePlan, fewerPlan) || !shapePlan.TensorArguments.AsSpan().SequenceEqual([0]) ||
            !fewerPlan.TensorArguments.AsSpan().SequenceEqual([0]))
            throw new InvalidDataException("A coordinate descriptor was copied to the worker or reused across cardinalities.");
        var x = f.Invoke(graph, "placeholder", f.String("x"));
        var descriptor = f.Invoke(graph, "placeholder", f.String("descriptor"));
        var offset = f.Invoke(graph, "placeholder", f.String("offset"));
        var shape = Node(f.Attr(f.Attr(aten, "sym_size"), "default"), descriptor);
        var width = Node(f.Attr(f.Import("operator"), "getitem"), shape, f.Integer(-1));
        var factor = Node(f.Attr(f.Import("operator"), "add"), width, offset);
        f.Invoke(graph, "output", Node(f.Attr(torch, "mul"), x, factor));
        var module = f.Invoke(f.Import("types"), "SimpleNamespace");
        Frame.Set(module, "graph", graph);
        var key = session.BindPlan(f, module, f.Tuple([source, source, f.Integer(1)]));
        FxPlan? first = null;
        foreach (var (columns, extra, value) in new[] { (3, 1, 2f), (5, 2, -3f), (3, 1, 4f) })
        {
            var input = new FxTensor(FxElementType.Float32, [1], BitConverter.GetBytes(value));
            var metadataOnly = new FxTensor(FxElementType.Float32, [2, columns], new byte[8 * columns]);
            var live = f.Tuple([codec.Write(input), codec.Write(metadataOnly), f.Integer(extra)]);
            var plan = session.ResolvePlan(f, live, key);
            first ??= plan;
            if (ReferenceEquals(plan, first) != (columns == 3) || plan.Region.Steps.Count != 1 ||
                !plan.TensorArguments.AsSpan().SequenceEqual([0]))
                throw new InvalidDataException("FX layout cache or metadata-only input binding failed.");
            var output = executor.Execute(plan.Region, [input], default).Single();
            if (BitConverter.ToSingle(output.Data) != value * (columns + extra))
                throw new InvalidDataException("A stale symbolic length reached the tensor operation.");
        }
        Console.Error.WriteLine($"PASS {checks} tensor properties against PyTorch, two live FX layouts, " +
            "three tensor calls and zero bytes from the descriptor-only input.");

        nint Node(nint target, params nint[] args) => f.Invoke(graph, "call_function", target, f.Tuple(args));
    }
}
