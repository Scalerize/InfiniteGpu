namespace InfiniteGPU.Compute.Models;

/// <summary>Contiguous output rows in a joined projection. The original source and row
/// order are preserved. No weight data is materialized while building the index.</summary>
internal readonly record struct ProjectionRange(string Name, long Start, long Rows, int Columns = 0)
{
    internal static ProjectionRange[] Attention(long rows, long query, string q, string k, string v)
    {
        if (query <= 0 || query >= rows || (rows - query) % 2 != 0)
            throw new InvalidDataException("A packed projection must contain Q followed by equally sized K and V.");
        long kv = (rows - query) / 2;
        return [new(q, 0, query), new(k, query, kv), new(v, query + kv, kv)];
    }

    internal static ProjectionRange[] FeedForward(long rows, string gate, string up)
    {
        if (rows < 2 || rows % 2 != 0)
            throw new InvalidDataException("A packed feed-forward projection must contain two equal parts.");
        return [new(gate, 0, rows / 2), new(up, rows / 2, rows / 2)];
    }

    internal (long Offset, long Length, long[] Dimensions) Slice(long offset, long length, long[] shape)
    {
        if (shape.Length is not (1 or 2) || shape[0] <= 0 || Rows <= 0 || Start < 0 ||
            Start > shape[0] - Rows || length <= 0 || length % shape[0] != 0 || offset < 0 ||
            length > long.MaxValue - offset)
            throw new InvalidDataException("Invalid contiguous projection row range.");
        long stride = length / shape[0];
        if (Columns != 0)
        {
            if (Columns < 1 || shape.Length != 1 || stride != 1 || Rows % Columns != 0)
                throw new InvalidDataException("Invalid contiguous matrix view.");
            return (offset + Start, Rows, [Rows / Columns, Columns]);
        }
        return (offset + Start * stride, Rows * stride, shape.Length == 1 ? [Rows] : [Rows, shape[1]]);
    }
}
