using System.Numerics;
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
    private static bool InspectsValue(TensorProperty property) =>
        !IsStatus(property) && !TensorAssertions.Handles(property) &&
        (TensorProperties.Inspection(property) is not (TensorInspection.None or TensorInspection.Predicate) ||
            property is TensorProperty.ShallowCopy or TensorProperty.InternalOverlap);

    private static void InspectContract(SignatureEvidence log, LibrarySchema schema, TensorProperty operation)
    {
        var real = new TensorMetadata(new(ScalarType.Float32, []), [], 0, false, null, element: BitConverter.GetBytes(-3.5f));
        var input = operation switch
        {
            TensorProperty.ImplicitInteger => new TensorMetadata(new(ScalarType.Int64, []), [], 0, false, null,
                element: BitConverter.GetBytes(-9L)),
            TensorProperty.NegativeView => new TensorMetadata(new(ScalarType.Float32, [2]), [1], 0, false, null, true),
            TensorProperty.Coalesced or TensorProperty.ShallowCopy =>
                TensorMetadata.Coordinate(new(ScalarType.Float32, [2, 3]), [2, 3], [3], false),
            TensorProperty.SameStorageView or TensorProperty.SameStorageElements =>
                new TensorMetadata(new(ScalarType.Float32, [3]), [1], 2, false, null, storageGroup: 0, storageBytes: 32),
            TensorProperty.InternalOverlap => new TensorMetadata(new(ScalarType.Float32, [2, 3]), [0, 1], 0),
            _ => real
        };
        TensorMetadata? other = operation switch
        {
            TensorProperty.ComplexParts => real,
            TensorProperty.ShallowCopy => real,
            TensorProperty.SameStorageView => new TensorMetadata(new(ScalarType.Float32, [3]), [1], 2,
                false, null, storageGroup: 0, storageBytes: 32),
            TensorProperty.SameStorageElements => new TensorMetadata(new(ScalarType.Float32, [2]), [1], 0,
                false, null, storageGroup: 1, storageBytes: 32),
            _ => null
        };
        ScalarValue? part = schema.Attributes.FirstOrDefault()?.Type switch
        {
            "bool" => new ScalarValue(true), "float" => new ScalarValue(.125), "int" => new ScalarValue(-5L), _ => null
        };
        var value = input.Read(operation, other: other, part: part);
        var expected = operation switch
        {
            TensorProperty.ImplicitInteger => new ScalarValue(-9L),
            TensorProperty.AsInteger => new ScalarValue(-3L),
            TensorProperty.AsFloat or TensorProperty.Item or TensorProperty.ImplicitScalar or
                TensorProperty.ImplicitFloat => new ScalarValue(-3.5),
            TensorProperty.ComplexParts => new ScalarValue(new Complex(-3.5, -3.5)),
            TensorProperty.ImplicitComplex => new ScalarValue(new Complex(-3.5, 0)),
            TensorProperty.ComplexReal => new ScalarValue(new Complex(-3.5, part!.Value.Real)),
            TensorProperty.ComplexImaginary => new ScalarValue(new Complex(part!.Value.Real, -3.5)),
            TensorProperty.NegativeView or TensorProperty.AsBoolean or TensorProperty.SameStorageView or
                TensorProperty.SameStorageElements => new ScalarValue(true),
            TensorProperty.InternalOverlap => new ScalarValue(1L),
            TensorProperty.Coalesced or TensorProperty.ShallowCopy => new ScalarValue(false),
            _ => throw new InvalidDataException(schema.Signature)
        };
        if (value.Scalar != expected) throw new InvalidDataException("Incorrect value for " + schema.Signature);
        log.Property(schema, other == null ? [input] : [input, other], value);
    }

    internal static void Values(string runtime, string model)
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
        var empty = f.Own(Api.PyDict_New());
        nint Real(float x) => codec.Write(new(FxElementType.Float32, [], BitConverter.GetBytes(x)));
        var real = Real(-3.5f);
        var integer = codec.Write(new(FxElementType.Int64, [], BitConverter.GetBytes(-9L)));
        var source = codec.Write(new(FxElementType.Float32, [2, 3], new byte[24]));
        var view = f.Invoke(source, "view_as", source);
        var slice = f.Invoke(source, "narrow", f.Integer(0), f.Integer(1), f.Integer(1));
        var expanded = f.Invoke(slice, "expand_as", source);
        var negative = f.Invoke(torch, "_neg_view", source);
        var sparse = f.Invoke(source, "to_sparse");
        var copy = f.Invoke(source, "clone");
        int cases = 0, assertions = 0;
        foreach (var schema in Schemas())
        {
            var property = AtenOperations.PropertyKind(schema) ?? throw new InvalidDataException();
            if (!InspectsValue(property)) continue;
            cases++;
            nint op = f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
            var inspection = TensorProperties.Inspection(property);
            void Check(nint first, nint second = 0)
            {
                using var scope = new Frame();
                var storage = new Dictionary<nint, int>();
                var local = new Tensors(scope, torch);
                var layouts = new Dictionary<nint, TensorMetadata> { [first] = local.Metadata(first, inspection, storage) };
                nint[] args = [first];
                if (second != 0)
                {
                    layouts[second] = local.Metadata(second, inspection, storage);
                    args = [first, second];
                }
                else if (schema.Attributes is [var attr])
                {
                    var part = attr.Type switch
                    {
                        "bool" => scope.Boolean(true),
                        "int" => scope.Integer(-5),
                        "float" => scope.Own(Api.PyFloat_FromDouble(.125)),
                        _ => throw new InvalidDataException()
                    };
                    args = attr.Position == 0 ? [part, first] : [first, part];
                }
                var arguments = scope.Tuple(args);
                if (compiler.Properties.Identify(scope, "call_function", op, arguments, empty) != schema)
                    throw new InvalidDataException("Unexpected tensor conversion identity.");
                var actual = compiler.Properties.Evaluate(scope, schema, op, arguments, empty, layouts);
                var expected = scope.Call(op, args);
                if (compiler.Scalars.Read(scope, actual) != compiler.Scalars.Read(scope, expected))
                    throw new InvalidDataException("Conversion mismatch for " + schema.Signature);
                assertions++;
            }

            switch (property)
            {
                case TensorProperty.Coalesced: Check(sparse); break;
                case TensorProperty.NegativeView: Check(source); Check(negative); break;
                case TensorProperty.InternalOverlap: Check(view); Check(expanded); break;
                case TensorProperty.ShallowCopy: Check(source, slice); Check(sparse, source); break;
                case TensorProperty.SameStorageElements:
                case TensorProperty.SameStorageView:
                    Check(source, view);
                    Check(source, copy);
                    Check(source, slice);
                    Check(source, real);
                    break;
                case TensorProperty.ImplicitInteger: Check(integer); break;
                case TensorProperty.ComplexParts: Check(real, integer); break;
                default: Check(real); break;
            }
        }
        if (cases != 23) throw new InvalidDataException("Incomplete conversion comparison.");
        ComparePredicates(f, codec, torch, aten, compiler);

        var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        var operand = f.Invoke(graph, "placeholder", f.String("x"));
        var scalar = f.Invoke(graph, "placeholder", f.String("value"));
        var factor = f.Invoke(graph, "call_method", f.String("item"), f.Tuple([scalar]));
        f.Invoke(graph, "output", f.Invoke(graph, "call_function", f.Attr(torch, "mul"), f.Tuple([operand, factor])));
        var module = f.Invoke(f.Import("types"), "SimpleNamespace");
        Frame.Set(module, "graph", graph);
        var key = session.BindPlan(f, module, f.Tuple([source, real]));
        FxPlan? firstPlan = null;
        foreach (var scale in new[] { -3.5f, .5f, -3.5f })
        {
            var input = new FxTensor(FxElementType.Float32, [1], BitConverter.GetBytes(2f));
            var plan = session.ResolvePlan(f, f.Tuple([codec.Write(input), Real(scale)]), key);
            firstPlan ??= plan;
            if (ReferenceEquals(plan, firstPlan) != (scale == -3.5f) ||
                !plan.TensorArguments.AsSpan().SequenceEqual([0]))
                throw new InvalidDataException("A value-dependent plan crossed a specialization boundary.");
            var result = executor.Execute(plan.Region, [input], default).Single();
            if (BitConverter.ToSingle(result.Data) != 2 * scale)
                throw new InvalidDataException("A stale tensor element reached a kernel.");
        }
        Console.Error.WriteLine($"PASS {cases} local tensor conversions and storage properties, {assertions} native comparisons, three value-dependent FX calls.");
    }
}
