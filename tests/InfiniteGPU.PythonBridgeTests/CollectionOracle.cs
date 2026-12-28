using System.Numerics;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.TestHost;
using C = InfiniteGPU.Compute.Operators.CollectionFunction;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class CollectionOracle
{
    private sealed record Example(CollectionValue[] Args, CollectionValue Value = default, CollectionValue? State = null);

    private static IEnumerable<LibrarySchema> Schemas() => AtenOperations.CollectionSignatures
        .OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Overload, StringComparer.Ordinal)
        .Select(x => AtenOperations.Resolve(x.Name, x.Overload) ?? throw new InvalidDataException("Collection schema missing."));

    internal static void Contracts()
    {
        var proof = new SignatureEvidence();
        int count = 0, writes = 0;
        foreach (var schema in Schemas())
        {
            proof.Verify(schema, () =>
            {
                var sample = Sample(schema);
                var operation = AtenOperations.BindCollection(schema, sample.Args);
                var actual = CollectionMath.Evaluate(operation, sample.Args);
                if (!Equal(actual.Value, sample.Value) || actual.Updated.HasValue != sample.State.HasValue ||
                    schema.WritesState != sample.State.HasValue ||
                    actual.Updated is { } update && !Equal(update, sample.State!.Value))
                    throw new InvalidDataException($"Wrong value or mutation for {schema.Name}.{schema.Overload}.");
                proof.Collection(schema, sample.Args, actual);
            });
            count++;
            if (schema.WritesState) writes++;
        }
        if (count != 182 || writes != 69) throw new InvalidDataException("Unexpected collection coverage.");
        proof.Complete(nameof(CollectionOracle));
        Console.WriteLine($"PASS {proof.CasesRun} primitive collection contracts.");
    }

    private static bool Equal(CollectionValue a, CollectionValue b) => a.Kind == b.Kind && (a.Kind switch
    {
        CollectionKind.None => true,
        CollectionKind.Scalar => a.Element == b.Element,
        CollectionKind.List => a.Items.AsSpan().SequenceEqual(b.Items.AsSpan()),
        _ => a.Entries.AsSpan().SequenceEqual(b.Entries.AsSpan())
    });

    private static ModelElement Int(long n) => new(new ScalarValue(n));
    private static ModelElement Flag(bool b) => new(new ScalarValue(b));
    private static ModelElement Real(double x) => new(new ScalarValue(x));
    private static ModelElement Number(double x, double y) => new(new ScalarValue(new Complex(x, y)));
    private static CollectionValue List(params ReadOnlySpan<ModelElement> items) => new([.. items]);
    private static CollectionValue Map(params ReadOnlySpan<ModelEntry> items) => new(CollectionKind.Map, [.. items]);
    private static CollectionValue Scalar(int value) => new(Int(value));
    private static CollectionValue Bool(bool value) => new(Flag(value));

    private static Example Sample(LibrarySchema schema)
    {
        var function = AtenOperations.CollectionOperation(schema) ?? throw new InvalidDataException("Missing collection function.");
        if (function == C.MapEmpty) return new([], Map());
        // Tensor-keyed maps are graph inputs. Their only optional attribute is the scalar value.
        if (AtenOperations.IsTensorMap(schema)) return DictionaryCase(function, "Tensor");
        if (AtenOperations.IsTensorComparison(schema))
        {
            var low = ModelElement.TensorValue(0, new ScalarValue(1L));
            var high = ModelElement.TensorValue(1, new ScalarValue(3L));
            var equal = ModelElement.TensorValue(2, new ScalarValue(1L));
            return function switch
            {
                C.ListCount => new([List(low, high, low), new(equal)], Scalar(2)),
                C.ListIndex => new([List(high, low), new(equal)], Scalar(1)),
                C.ListEqual => new([List(low, high), List(equal, high)], Bool(true)),
                C.ListNotEqual => new([List(low, high), List(high, equal)], Bool(true)),
                C.ListRemove => new([List(high, low, high), new(equal)], State: List(high, high)),
                C.ListSortInPlace => new([List(low, high), Bool(true)], State: List(high, low)),
                C.ListSort => new([List(high, low)], List(low, high)),
                _ => throw new InvalidDataException("A tensor list overload lacks an oracle.")
            };
        }
        if (AtenOperations.IsPairSort(schema))
        {
            var low = new ModelEntry(Int(1), Int(-2));
            var mid = new ModelEntry(Int(1), Int(8));
            var high = new ModelEntry(Int(5), Int(0));
            var pairs = new CollectionValue(CollectionKind.Entries, [high, low, mid]);
            return schema.WritesState
                ? new([pairs, Bool(true)], State: new CollectionValue(CollectionKind.Entries, [high, mid, low]))
                : new([pairs], new CollectionValue(CollectionKind.Entries, [low, mid, high]));
        }
        string type = schema.Attributes[0].Type;
        if (type.StartsWith("Dict[", StringComparison.Ordinal) || type.StartsWith("List[Tuple[", StringComparison.Ordinal))
            return DictionaryCase(function, schema.Overload.Split('_')[^1]);
        (ModelElement a, ModelElement b, ModelElement c, ModelElement sum) = type switch
        {
            "List[bool]" => (Flag(false), Flag(true), Flag(true), Int(2)),
            "List[float]" => (Real(0), Real(1.25), Real(2.5), Real(3.75)),
            "List[complex]" => (Number(0, 0), Number(2, 1), Number(1, -3), Number(3, -2)),
            "List[str]" => (new ModelElement("a"), new ModelElement("b"), new ModelElement("c"), default),
            _ => (Int(0), Int(2), Int(3), Int(5))
        };
        var first = List(c, a, b, a);
        var second = List(b, a);
        var both = List(c, a, b, a, b, a);
        var extended = List(c, a, b, a, b);
        var assigned = List(c, b, b, a);
        var repeated = List(b, a, b, a);
        return function switch
        {
            C.ListDelete => new([first, Scalar(-2)], State: List(c, a, a)),
            C.ListSize => new([first], first),
            C.ListGetItem => new([first, Scalar(-2)], new(b)),
            C.ListBroadcast => new([List(Int(3), Int(1)), List(Int(1), Int(4))], List(Int(3), Int(4))),
            C.ListSetItem => new([first, Scalar(1), new(b)], assigned, assigned),
            C.ListDifferentSize => new([first, second], first),
            C.ListConcat => new([first, second], both),
            C.ListConcatInPlace => new([first, second], both, both),
            C.ListAppend => new([first, new(b)], extended, extended),
            C.ListClear => new([first], State: List()),
            C.ListCopy => new([first], first),
            C.ListExtend => new([first, second], State: both),
            C.ListInsert => new([first, Scalar(1), new(b)], State: List(c, b, a, b, a)),
            C.ListLength => new([first], Scalar(4)),
            C.ListRepeat => new([second, Scalar(2)], repeated),
            C.ListRepeatRight => new([Scalar(2), second], repeated),
            C.ListRepeatInPlace => new([second, Scalar(2)], repeated, repeated),
            C.ListPop => new([first, Scalar(-2)], new(b), List(c, a, a)),
            C.ListReverse => new([first], State: List(a, b, a, c)),
            C.ListSlice => new([first, Scalar(0), Scalar(4), Scalar(2)], List(c, b)),
            C.ListSortInPlace => new([first, Bool(true)], State: List(c, b, a, a)),
            C.ListSort => new([first], List(a, a, b, c)),
            C.ListSum => new([first], new(sum)),
            C.ListRemove => new([first, new(a)], State: List(c, b, a)),
            C.ListAll => new([first], Bool(false)),
            C.ListAny => new([first], Bool(true)),
            C.ListCount => new([first, new(a)], Scalar(2)),
            C.ListEqual => new([first, second], Bool(false)),
            C.ListNotEqual => new([first, second], Bool(true)),
            C.ListIndex => new([first, new(a)], Scalar(1)),
            C.ListContains => new([first, new(b)], Bool(true)),
            _ => throw new InvalidDataException("A list fixture is missing.")
        };
    }

    private static Example DictionaryCase(CollectionFunction function, string keyType)
    {
        (ModelElement a, ModelElement b) = keyType switch
        {
            "Tensor" => (ModelElement.TensorKey(0), ModelElement.TensorKey(1)),
            "int" => (Int(4), Int(3)),
            "bool" => (Flag(true), Flag(false)),
            "float" => (Real(1.5), Real(2.5)),
            "complex" => (Number(1, 2), Number(2, 1)),
            "str" => (new ModelElement("aa"), new ModelElement("bb")),
            _ => throw new InvalidDataException("Unknown dictionary key fixture.")
        };
        var x = new ModelEntry(a, Int(7));
        var y = new ModelEntry(b, Int(9));
        var z = new ModelEntry(b, Int(5));
        var all = Map(x, y);
        var one = Map(x);
        var entries = new CollectionValue(CollectionKind.Entries, [x, y]);
        return function switch
        {
            C.MapDelete => new([all, new(b)], State: one),
            C.MapContains => new([all, new(a)], Bool(true)),
            C.MapAt => new([all, new(b)], Scalar(9)),
            C.MapSetItem => new([all, new(b), Scalar(5)], State: Map(x, z)),
            C.MapClear => new([all], State: Map()),
            C.MapCopy => new([all], all),
            C.MapCreate => new([new(CollectionKind.Entries, [x, z, y])], all),
            C.MapGet => new([all, new(a)], Scalar(7)),
            C.MapGetOrDefault => new([one, new(b), Scalar(5)], Scalar(5)),
            C.MapItems => new([all], entries),
            C.MapKeys => new([all], List(a, b)),
            C.MapLength => new([all], Scalar(2)),
            C.MapPop => new([all, new(b)], Scalar(9), one),
            C.MapPopOrDefault => new([one, new(b), Scalar(5)], Scalar(5), one),
            C.MapPopItem => new([all], new(CollectionKind.Pair, [x]), Map(y)),
            C.MapSetDefault => new([one, new(b), Scalar(9)], Scalar(9), all),
            C.MapUpdate => new([all, Map(z)], State: Map(x, z)),
            C.MapValues => new([all], List(Int(7), Int(9))),
            _ => throw new InvalidDataException("A dictionary fixture is missing.")
        };
    }
}
