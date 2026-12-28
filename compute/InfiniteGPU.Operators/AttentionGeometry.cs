namespace InfiniteGPU.Compute.Operators;

/// <summary>Logical [batch, head, token, channel] axes shared by inspection, planning and execution.</summary>
public readonly record struct AttentionGeometry(long Batch, long Heads, long KeyHeads, long Queries,
    long Keys, long Total, long KeyWidth, long ValueWidth, int Type, int ValueType,
    bool ExplicitHeads = false, bool CombinedState = false, long? Capacity = null, bool Variable = false)
{
    public long[] Scores => [Batch, Heads, Queries, Total];
    public long[] Output => ExplicitHeads ? [Batch, Heads, Queries, ValueWidth]
        : [Batch, Queries, checked(Heads * ValueWidth)];

    public static AttentionGeometry? Resolve(ReadOnlySpan<long> query, ReadOnlySpan<long> key,
        ReadOnlySpan<long> value, int type, int valueType, long? queryHeads = null, long? keyHeads = null)
    {
        if (query.Length is not (3 or 4) || key.Length != query.Length || value.Length != query.Length ||
            query[0] != key[0] || query[0] != value[0] || key[^2] != value[^2]) return null;

        bool separate = query.Length == 4;
        long heads = queryHeads ?? (separate ? query[1] : 0);
        long shared = keyHeads ?? (separate ? key[1] : 0);
        if (heads <= 0 || shared <= 0 || heads % shared != 0 ||
            separate && (heads != query[1] || shared != key[1] || shared != value[1])) return null;
        long width = Channels(query[^1], heads);
        long values = Channels(value[^1], shared);
        if (width <= 0 || values <= 0 || width != Channels(key[^1], shared)) return null;
        return new(query[0], heads, shared, query[^2], key[^2], key[^2], width, values, type, valueType, separate);

        long Channels(long size, long count) => separate ? size : size % count == 0 ? size / count : 0;
    }

    public long? History(ReadOnlySpan<long> key, ReadOnlySpan<long> value) =>
        key is [var rows, var heads, var length, var width] &&
        rows == Batch && heads == KeyHeads && width == KeyWidth &&
        value.SequenceEqual([rows, heads, length, ValueWidth]) ? length : null;

    public bool CanBroadcastMask(ReadOnlySpan<long> mask, bool padPrefix = false)
    {
        if (mask.Length > 4) return false;
        long[] scores = Scores;
        if (padPrefix && !mask.IsEmpty && mask[^1] < Total) scores[^1] = mask[^1];
        return TensorDimensions.Broadcast(scores, mask) is { } shape && shape.AsSpan().SequenceEqual(scores);
    }
}
