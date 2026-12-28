using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;
using F = InfiniteGPU.Compute.Operators.CollectionFunction;

namespace InfiniteGPU.Runtime;

public static partial class CollectionMath
{
    private static CollectionResult Map(CollectionFunction op, ReadOnlySpan<CollectionValue> args)
    {
        if (op == F.MapCreate)
            return args[0].Kind == CollectionKind.Entries ? new(Merge([], args[0].Entries)) : throw Unsupported();
        if (args[0].Kind != CollectionKind.Map) throw Unsupported();
        var entries = args[0].Entries;
        switch (op)
        {
            case F.MapLength: return Scalar(entries.Length);
            case F.MapCopy: return new(args[0]);
            case F.MapKeys: return new(new CollectionValue([.. entries.Select(static item => item.Key)]));
            case F.MapValues: return new(new CollectionValue([.. entries.Select(static item => item.Value)]));
            case F.MapItems: return new(new CollectionValue(CollectionKind.Entries, entries));
            case F.MapClear: return new(default, new CollectionValue(CollectionKind.Map, []));
            case F.MapUpdate when args[1].Kind == CollectionKind.Map:
                return new(default, Merge(entries, args[1].Entries));
            case F.MapPopItem:
                // ATen removes the first insertion.
                if (entries.IsEmpty) throw Unsupported();
                return new(new CollectionValue(CollectionKind.Pair, [entries[0]]),
                    new CollectionValue(CollectionKind.Map, entries.RemoveAt(0)));
        }

        if (args.Length < 2) throw Unsupported();
        var key = args[1].Element;
        int position = -1;
        for (int i = 0; i < entries.Length; i++)
            if (entries[i].Key == key)
            {
                position = i;
                break;
            }
        bool found = position >= 0;
        switch (op)
        {
            case F.MapContains: return Scalar(found);
            case F.MapAt when found:
            case F.MapGet when found:
            case F.MapGetOrDefault when found:
                return Scalar(entries[position].Value);
            case F.MapGet: return default;
            case F.MapPopOrDefault when !found: return new(args[2], args[0]);
            case F.MapGetOrDefault: return new(args[2]);
            case F.MapPop when found:
            case F.MapPopOrDefault when found:
            case F.MapDelete when found:
                return new(op == F.MapDelete ? default : new CollectionValue(entries[position].Value),
                    new CollectionValue(CollectionKind.Map, entries.RemoveAt(position)));
            case F.MapSetDefault when found:
                return new(new CollectionValue(entries[position].Value), args[0]);
            case F.MapSetItem:
            case F.MapSetDefault:
                if (!found && entries.Length == CollectionValue.Limit) throw Unsupported();
                var item = new ModelEntry(key, args[2].Element);
                var updated = found ? entries.SetItem(position, item) : entries.Add(item);
                return new(op == F.MapSetDefault ? args[2] : default, new CollectionValue(CollectionKind.Map, updated));
            default: throw Unsupported();
        }
    }

    private static CollectionValue Merge(ImmutableArray<ModelEntry> left, ImmutableArray<ModelEntry> right)
    {
        var result = new OrderedDictionary<ModelElement, ModelElement>(Math.Max(left.Length, right.Length));
        foreach (var item in left) result.Add(item.Key, item.Value);
        foreach (var item in right)
        {
            result[item.Key] = item.Value;
            if (result.Count > CollectionValue.Limit) throw Unsupported();
        }
        var entries = ImmutableArray.CreateBuilder<ModelEntry>(result.Count);
        foreach (var (key, value) in result) entries.Add(new(key, value));
        return new(CollectionKind.Map, entries.MoveToImmutable());
    }
}
