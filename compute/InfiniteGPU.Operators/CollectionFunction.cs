using System.Collections.Immutable;
using System.Numerics;
using System.Text;

namespace InfiniteGPU.Compute.Operators;

public enum CollectionFunction
{
    ListDelete, ListSize, ListGetItem, ListBroadcast, ListSetItem,
    ListDifferentSize, ListConcat, ListConcatInPlace, ListAppend, ListClear,
    ListCopy, ListExtend, ListInsert, ListLength, ListRepeat,
    ListRepeatRight, ListRepeatInPlace, ListPop, ListReverse, ListSlice,
    ListSortInPlace, ListSort, ListSum, ListRemove, ListAll,
    ListAny, ListCount, ListEqual, ListNotEqual, ListIndex,
    ListContains, MapDelete, MapContains, MapAt, MapSetItem,
    MapClear, MapCopy, MapCreate, MapGet, MapGetOrDefault,
    MapItems, MapKeys, MapLength, MapPop, MapPopOrDefault,
    MapPopItem, MapSetDefault, MapUpdate, MapValues, MapEmpty
}

public readonly record struct CollectionCall(CollectionFunction Function, ScalarType ElementType, bool CompareValues = false);

public enum CollectionKind { None, Scalar, List, Map, Entries, Pair }

/// <summary>Primitive, finite model attributes only. Equality cannot call a model-supplied method.</summary>
public readonly record struct ModelElement
{
    public ScalarValue Numeric { get; }
    public string? Text { get; }
    public int? TensorOrdinal { get; }

    private ModelElement(int slot) => TensorOrdinal = slot;
    public static ModelElement TensorKey(int slot) => (uint)slot < CollectionValue.Limit
        ? new ModelElement(slot) : throw new NotSupportedException("Invalid graph-local tensor key.");
    private ModelElement(int slot, ScalarValue number) : this(number) => TensorOrdinal = slot;
    public static ModelElement TensorValue(int slot, ScalarValue number) => (uint)slot < CollectionValue.Limit
        ? new ModelElement(slot, number) : throw new NotSupportedException("Invalid graph-local tensor value.");
    public ScalarType Type => Text == null ? Numeric.Type : ScalarType.String;

    public ModelElement(ScalarValue numeric)
    {
        if (numeric.Type is not (ScalarType.Int64 or ScalarType.Bool or ScalarType.Float64 or ScalarType.Complex128)
            || !Complex.IsFinite(numeric.Number)) throw new NotSupportedException("Unsupported model scalar.");
        Numeric = numeric;
    }

    public ModelElement(string value)
    {
        // Map labels are opaque Unicode identifiers. Keep TextValue's ASCII
        // restriction on executable text expressions, not on dictionary keys.
        if (value is null || value.Length > TextValue.MaximumCharacters || value.Contains('\0'))
            throw new NotSupportedException("Invalid collection label.");
        for (int i = 0; i < value.Length; ++i)
        {
            if (!char.IsSurrogate(value[i])) continue;
            if (!Rune.TryGetRuneAt(value, i, out _)) throw new NotSupportedException("Invalid collection label.");
            ++i;
        }
        Text = value;
    }

    public bool SameType(ModelElement other) => Type == other.Type && TensorOrdinal.HasValue == other.TensorOrdinal.HasValue;
}

public readonly record struct ModelEntry(ModelElement Key, ModelElement Value);

/// <summary>One level of homogeneous primitive values. A map and a list of pairs
/// retain insertion order. Only the latter may have duplicate keys.</summary>
public readonly struct CollectionValue
{
    public const int Limit = TensorSequence<ModelElement>.Limit;
    public CollectionKind Kind { get; }
    private readonly ImmutableArray<ModelElement> _items;
    private readonly ImmutableArray<ModelEntry> _entries;
    private readonly ModelElement _element;

    public ModelElement Element => Kind == CollectionKind.Scalar ? _element : throw Unsupported();
    public ImmutableArray<ModelElement> Items => Kind == CollectionKind.List ? _items : throw Unsupported();
    public ImmutableArray<ModelEntry> Entries =>
        Kind is CollectionKind.Map or CollectionKind.Entries or CollectionKind.Pair ? _entries : throw Unsupported();

    public CollectionValue(ModelElement element)
    {
        Validate(element);
        Kind = CollectionKind.Scalar;
        _element = element;
    }

    public CollectionValue(ImmutableArray<ModelElement> items)
    {
        if (items.IsDefault || items.Length > Limit) throw Unsupported();
        int remaining = TextValue.MaximumCharacters;
        foreach (var item in items)
            if (!item.SameType(items[0]) || (remaining -= Validate(item)) < 0) throw Unsupported();
        Kind = CollectionKind.List;
        _items = items;
    }

    public CollectionValue(CollectionKind kind, ImmutableArray<ModelEntry> entries)
    {
        if (entries.IsDefault || entries.Length > Limit ||
            kind is not (CollectionKind.Map or CollectionKind.Entries or CollectionKind.Pair) ||
            kind == CollectionKind.Pair && entries.Length != 1) throw Unsupported();
        int remaining = TextValue.MaximumCharacters;
        HashSet<ModelElement>? keys = kind == CollectionKind.Map ? [] : null;
        foreach (var (key, value) in entries)
        {
            if (!key.SameType(entries[0].Key) || !value.SameType(entries[0].Value) ||
                (remaining -= Validate(key) + Validate(value)) < 0 || keys?.Add(key) == false) throw Unsupported();
        }
        Kind = kind;
        _entries = entries;
    }

    private static int Validate(ModelElement element) => element.Text?.Length ??
        (element.TensorOrdinal.HasValue || element.Numeric.Type != ScalarType.Unknown ? 0 : throw Unsupported());

    private static NotSupportedException Unsupported() => new("Unsupported model collection.");
}

/// <summary>Mutations are returned as data. The bridge commits them only to a collection
/// that it materialized privately while compiling this invocation.</summary>
public readonly record struct CollectionResult(CollectionValue Value, CollectionValue? Updated = null);
