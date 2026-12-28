using InfiniteGPU.Compute.Operators;
using F = InfiniteGPU.Compute.Operators.CollectionFunction;

namespace InfiniteGPU.Runtime;

public static partial class CollectionMath
{
    private static CollectionResult CompareTensorValues(CollectionFunction op, ReadOnlySpan<CollectionValue> args)
    {
        var items = args[0].Items;
        if (op is F.ListSort or F.ListSortInPlace)
        {
            var ordered = Sort(items, op == F.ListSortInPlace && args[1].Element.Numeric.Boolean);
            // Do not guess which of two distinguishable equal tensors a non-stable sort would return.
            for (int i = 1; i < ordered.Length; ++i)
                if (ordered[i - 1].Numeric.Equals(ordered[i].Numeric) &&
                    ordered[i - 1].TensorOrdinal != ordered[i].TensorOrdinal) throw Unsupported();
            return op == F.ListSort ? new(new CollectionValue(ordered)) : Changed(ordered);
        }
        if (op is F.ListEqual or F.ListNotEqual)
        {
            var other = args[1].Items;
            bool equal = items.Length == other.Length;
            for (int i = 0; equal && i < items.Length; ++i) equal = items[i].Numeric.Equals(other[i].Numeric);
            return Scalar((op == F.ListEqual) == equal);
        }
        int count = 0, first = -1;
        var key = args[1].Element.Numeric;
        for (int i = 0; i < items.Length; ++i)
        {
            if (!items[i].Numeric.Equals(key)) continue;
            if (first < 0) first = i;
            if (op != F.ListCount) break;
            ++count;
        }
        return op switch
        {
            F.ListCount => Scalar(count),
            F.ListIndex when first >= 0 => Scalar(first),
            F.ListRemove when first >= 0 => Changed(items.RemoveAt(first)),
            _ => throw Unsupported()
        };
    }
}
