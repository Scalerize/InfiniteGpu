using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static CollectionValue CollectionDefault(SchemaAttribute attribute)
    {
        var value = TextDefault(attribute);
        return value.Kind switch
        {
            TextValueKind.None => default,
            TextValueKind.Boolean => new(new ModelElement(new ScalarValue(value.Boolean))),
            TextValueKind.Integer => new(new ModelElement(new ScalarValue(value.Integer))),
            _ => throw InvalidCollection()
        };
    }

    /// <summary>Bind the concrete primitive types of a list or dictionary. Each occurrence
    /// of the same generic type parameter must agree, including a default or inserted value.</summary>
    public static CollectionCall BindCollection(LibrarySchema schema, ReadOnlySpan<CollectionValue> args)
    {
        if (CollectionOperation(schema) is not { } function) throw InvalidCollection();
        if (IsTensorMap(schema)) return BindTensorMap(schema, function, args);
        if (IsTensorComparison(schema)) return BindTensorComparison(schema, function, args);
        if (schema.Attributes.Length != args.Length) throw InvalidCollection();
        ScalarType parameter = ScalarType.Unknown;
        ScalarType storage = ScalarType.Unknown;
        for (int i = 0; i < args.Length; i++)
        {
            var definition = schema.Attributes[i];
            if (definition.Position != i || definition.KeywordOnly) throw InvalidCollection();
            var value = args[i];
            if (value.Kind == CollectionKind.Scalar && value.Element.TensorOrdinal.HasValue ||
                value.Kind == CollectionKind.List && !value.Items.IsEmpty && value.Items[0].TensorOrdinal.HasValue ||
                value.Kind is CollectionKind.Entries or CollectionKind.Map or CollectionKind.Pair &&
                !value.Entries.IsEmpty && (value.Entries[0].Key.TensorOrdinal.HasValue ||
                    value.Entries[0].Value.TensorOrdinal.HasValue)) throw InvalidCollection();
            if (value.Kind == CollectionKind.None && definition.Nullable) continue;
            if (i == 0 && IsPairSort(schema))
            {
                if (value.Kind != CollectionKind.Entries || !value.Entries.IsEmpty &&
                    (value.Entries[0].Key.Type == ScalarType.Complex128 ||
                     value.Entries[0].Value.Type == ScalarType.Complex128)) throw InvalidCollection();
                continue;
            }
            var type = definition.Type.AsSpan();
            if (type.StartsWith("List[Tuple[", StringComparison.Ordinal))
            {
                if (value.Kind != CollectionKind.Entries || !type.EndsWith(", tVal]]", StringComparison.Ordinal))
                    throw InvalidCollection();
                MatchEntries(value, type[11..^8]);
            }
            else if (type.StartsWith("Dict[", StringComparison.Ordinal))
            {
                if (value.Kind != CollectionKind.Map || !type.EndsWith(", t]", StringComparison.Ordinal))
                    throw InvalidCollection();
                MatchEntries(value, type[5..^4]);
            }
            else if (type.StartsWith("List[", StringComparison.Ordinal))
            {
                if (value.Kind != CollectionKind.List) throw InvalidCollection();
                var actual = value.Items.IsEmpty ? ScalarType.Unknown : value.Items[0].Type;
                var declared = type[5..^1];
                var bound = Match(declared, actual);
                if (storage == ScalarType.Unknown) storage = bound;
            }
            else
            {
                if (value.Kind != CollectionKind.Scalar) throw InvalidCollection();
                _ = Match(type, value.Element.Type);
            }
        }
        return new(function, storage);

        void MatchEntries(CollectionValue value, ReadOnlySpan<char> name)
        {
            var entries = value.Entries;
            var key = Match(name, entries.IsEmpty ? ScalarType.Unknown : entries[0].Key.Type);
            if (storage == ScalarType.Unknown) storage = key;
            if (!entries.IsEmpty) _ = Match("t", entries[0].Value.Type);
        }

        ScalarType Match(ReadOnlySpan<char> declared, ScalarType actual)
        {
            if (declared is "t" or "Any")
            {
                if (parameter == ScalarType.Unknown) parameter = actual;
                if (actual != ScalarType.Unknown && actual != parameter) throw InvalidCollection();
                return parameter;
            }
            var expected = declared switch
            {
                "str" => ScalarType.String,
                "int" or "Optional[int]" => ScalarType.Int64,
                "float" => ScalarType.Float64,
                "bool" => ScalarType.Bool,
                "complex" => ScalarType.Complex128,
                _ => throw InvalidCollection()
            };
            if (actual != ScalarType.Unknown && expected != actual) throw InvalidCollection();
            return expected;
        }
    }

    public static bool IsPairSort(LibrarySchema schema) =>
        schema is { Overload: "any", Name: "sort" or "sorted" };

    private static NotSupportedException InvalidCollection() =>
        new("Expected a complete ATen primitive collection overload.");
}
