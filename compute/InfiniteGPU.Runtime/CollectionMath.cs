using System.Collections.Immutable;
using System.Numerics;
using InfiniteGPU.Compute.Operators;
using F = InfiniteGPU.Compute.Operators.CollectionFunction;

namespace InfiniteGPU.Runtime;

/// <summary>Pure, shape-bounded evaluation of primitive model collections. No tensor or
/// user-defined equality, conversion, iterator or ordering hook participates in this path.</summary>
public static partial class CollectionMath
{
    public static CollectionResult Evaluate(CollectionCall call, ReadOnlySpan<CollectionValue> args)
    {
        if (args.Length != Arity(call.Function)) throw Unsupported();
        var op = call.Function;
        if (op == F.MapEmpty) return new(new CollectionValue(CollectionKind.Map, []));
        if (call.CompareValues) return CompareTensorValues(op, args);
        if (args[0].Kind == CollectionKind.Entries && op is F.ListSort or F.ListSortInPlace)
            return SortPairs(args[0].Entries, op == F.ListSortInPlace, args);
        if (args[0].Kind is CollectionKind.Map or CollectionKind.Entries)
            return Map(op, args);
        var list = op == F.ListRepeatRight ? args[1] : args[0];
        var items = list.Items;
        switch (op)
        {
            case F.ListSize:
            case F.ListCopy:
                return new(list);
            case F.ListLength: return Scalar(items.Length);
            case F.ListGetItem: return Scalar(new TensorSequence<ModelElement>(items).At(Integer(args[1])));
            case F.ListDifferentSize:
                return new(items.AsSpan().SequenceEqual(args[1].Items.AsSpan()) ? default : list);
            case F.ListBroadcast:
                var shape = TensorDimensions.Broadcast(Dimensions(items), Dimensions(args[1].Items)) ?? throw Unsupported();
                return new(new CollectionValue([.. shape.Select(static dim => Item(dim))]));
            case F.ListEqual:
            case F.ListNotEqual:
                return Scalar((op == F.ListEqual) == items.AsSpan().SequenceEqual(args[1].Items.AsSpan()));
            case F.ListAny:
                return Scalar(items.Any(static x => x.Numeric.Real != 0));
            case F.ListAll:
                return Scalar(items.All(static x => x.Numeric.Real != 0));
            case F.ListSum:
                return Scalar(Sum(items, call.ElementType));
            case F.ListCount:
                int count = 0;
                foreach (var item in items)
                    if (item == args[1].Element) ++count;
                return Scalar(count);
            case F.ListContains:
            case F.ListIndex:
            case F.ListRemove:
                int position = items.IndexOf(args[1].Element);
                if (op == F.ListContains) return Scalar(position >= 0);
                if (position < 0) throw Unsupported();
                return op == F.ListIndex ? Scalar(position) : Changed(items.RemoveAt(position));
            case F.ListSlice:
                var slice = ValueSlice.Create(items.Length, Optional(args[1]), Optional(args[2]), Integer(args[3]));
                var parts = ImmutableArray.CreateBuilder<ModelElement>(slice.Length);
                for (int i = 0; i < slice.Length; ++i) parts.Add(items[slice.At(i)]);
                return new(new CollectionValue(parts.MoveToImmutable()));
            case F.ListConcat:
            case F.ListConcatInPlace:
            case F.ListExtend:
                var extra = args[1].Items;
                if (items.Length + extra.Length > CollectionValue.Limit) throw Unsupported();
                var joined = new CollectionValue(items.AddRange(extra));
                return op == F.ListConcat ? new(joined) : new(op == F.ListExtend ? default : joined, joined);
            case F.ListRepeat:
            case F.ListRepeatRight:
            case F.ListRepeatInPlace:
                long copies = Integer(op == F.ListRepeatRight ? args[0] : args[1]);
                if (copies < 0 || items.IsEmpty) copies = 0;
                if (copies > 0 && copies > CollectionValue.Limit / items.Length) throw Unsupported();
                var repeated = ImmutableArray.CreateBuilder<ModelElement>((int)copies * items.Length);
                for (int i = 0; i < copies; ++i) repeated.AddRange(items);
                var result = new CollectionValue(repeated.MoveToImmutable());
                return new(result, op == F.ListRepeatInPlace ? result : null);
            case F.ListClear: return Changed([]);
            case F.ListReverse: return Changed([.. items.Reverse()]);
            case F.ListSetItem:
                long at = Integer(args[1]);
                if (at < 0) at += items.Length;
                if (at < 0 || at >= items.Length) throw Unsupported();
                return Changed(items.SetItem((int)at, args[2].Element), returnList: true);
            case F.ListAppend:
                return Changed(new TensorSequence<ModelElement>(items).Insert(args[1].Element).Items, returnList: true);
            case F.ListInsert:
                long index = Math.Clamp(Integer(args[1]), -items.Length, items.Length);
                return Changed(new TensorSequence<ModelElement>(items).Insert(args[2].Element, index).Items);
            case F.ListDelete:
            case F.ListPop:
                var sequence = new TensorSequence<ModelElement>(items);
                long removeAt = Integer(args[1]);
                var removed = op == F.ListPop ? new CollectionValue(sequence.At(removeAt)) : default;
                return new(removed, new CollectionValue(sequence.Erase(removeAt).Items));
            case F.ListSort:
            case F.ListSortInPlace:
                var sorted = Sort(items, op == F.ListSortInPlace && args[1].Element.Numeric.Boolean);
                return op == F.ListSort ? new(new CollectionValue(sorted)) : Changed(sorted);
            default: throw Unsupported();
        }
    }

    private static int Arity(CollectionFunction op) => op switch
    {
        F.MapEmpty => 0,
        F.ListSize or F.ListCopy or F.ListLength or F.ListAny or F.ListAll or F.ListSum or
        F.ListClear or F.ListReverse or F.ListSort or F.MapCreate or F.MapLength or F.MapCopy or
        F.MapKeys or F.MapValues or F.MapItems or F.MapClear or F.MapPopItem => 1,
        F.ListSetItem or F.ListInsert or F.MapSetItem or F.MapGetOrDefault or F.MapPopOrDefault or
        F.MapSetDefault => 3,
        F.ListSlice => 4,
        _ => 2
    };

    private static long[] Dimensions(ImmutableArray<ModelElement> values)
    {
        if (values.Length > 64) throw Unsupported();
        return [.. values.Select(static x => x.Numeric.Integer >= 0 ? x.Numeric.Integer : throw Unsupported())];
    }

    private static CollectionResult SortPairs(ImmutableArray<ModelEntry> items, bool update, ReadOnlySpan<CollectionValue> args)
    {
        bool reverse = update && args[1].Element.Numeric.Boolean;
        var ordered = items.ToArray();
        Array.Sort(ordered, reverse ? static (a, b) => ComparePair(b, a) : ComparePair);
        var result = new CollectionValue(CollectionKind.Entries, [.. ordered]);
        return update ? new(default, result) : new(result);

        static int ComparePair(ModelEntry a, ModelEntry b)
        {
            int byKey = Compare(a.Key, b.Key);
            return byKey == 0 ? Compare(a.Value, b.Value) : byKey;
        }

        static int Compare(ModelElement a, ModelElement b) => a.Type switch
        {
            ScalarType.String => string.CompareOrdinal(a.Text, b.Text),
            ScalarType.Bool => a.Numeric.Boolean.CompareTo(b.Numeric.Boolean),
            ScalarType.Int64 => a.Numeric.Integer.CompareTo(b.Numeric.Integer),
            ScalarType.Float64 => a.Numeric.Real.CompareTo(b.Numeric.Real),
            _ => throw Unsupported()
        };
    }

    private static ImmutableArray<ModelElement> Sort(ImmutableArray<ModelElement> items, bool reverse)
    {
        if (items.IsEmpty) return items;
        return items[0].Type switch
        {
            ScalarType.String => Ordered(static e => e.Text!, StringComparer.Ordinal),
            ScalarType.Int64 => Ordered(static e => e.Numeric.Integer),
            ScalarType.Bool => Ordered(static e => e.Numeric.Boolean),
            ScalarType.Float64 => Ordered(static e => e.Numeric.Real),
            _ => throw Unsupported()
        };

        ImmutableArray<ModelElement> Ordered<T>(Func<ModelElement, T> selector, IComparer<T>? comparer = null) =>
            reverse ? [.. items.OrderByDescending(selector, comparer)] : [.. items.OrderBy(selector, comparer)];
    }

    private static ModelElement Sum(ImmutableArray<ModelElement> items, ScalarType type)
    {
        if (type == ScalarType.Complex128)
        {
            Complex value = Complex.Zero;
            foreach (var item in items) value += item.Numeric.Number;
            return new(new ScalarValue(value));
        }
        if (type == ScalarType.Float64)
        {
            double value = 0;
            foreach (var item in items) value += item.Numeric.Real;
            return new(new ScalarValue(value));
        }
        long total = 0;
        foreach (var item in items)
            total = checked(total + (type == ScalarType.Bool ? item.Numeric.Boolean ? 1L : 0L : item.Numeric.Integer));
        return Item(total);
    }

    private static long? Optional(CollectionValue input) => input.Kind == CollectionKind.None ? null : Integer(input);
    private static long Integer(CollectionValue input) => input.Element.Numeric.Integer;
    private static ModelElement Item(long number) => new(new ScalarValue(number));
    private static CollectionResult Scalar(ModelElement element) => new(new CollectionValue(element));
    private static CollectionResult Scalar(bool value) => Scalar(new ModelElement(new ScalarValue(value)));
    private static CollectionResult Scalar(long number) => Scalar(Item(number));
    private static CollectionResult Changed(ImmutableArray<ModelElement> items, bool returnList = false)
    {
        var next = new CollectionValue(items);
        return new(returnList ? next : default, next);
    }

    private static NotSupportedException Unsupported() => new("Unsupported model collection operation.");
}
