using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

/// <summary>Project a band of signed distances for a query tile against all keys.
/// One diagonal view selects the score at each relative offset.</summary>
internal static class RelativeScores
{
    internal static Tensor Shifted(Tensor query, Tensor keys, long first, long rows)
    {
        using var scope = NewDisposeScope();
        long length = query.size(2);
        // Speech tables order keys by j - i and share their projections across tiles.
        var band = keys.narrow(-1, length - first - rows, length + rows - 1);
        var scores = Diagonals(query.narrow(2, first, rows), band);
        return scores.mul_(1 / Math.Sqrt(query.size(-1))).MoveToOuterDisposeScope();
    }

    internal static Tensor Learned(Tensor query, Tensor? key, Tensor table, long center, long first, long rows,
        CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        ct.ThrowIfCancellationRequested();
        long length = query.size(2), width = query.size(3);
        if (query.size(0) != 1 || table.ndim != 2 || table.size(1) != width || rows < 1 || first < 0 ||
            first > length - rows || center < length - 1 || center > table.size(0) - length)
            throw new InvalidDataException("Invalid relative position band.");

        // Learned text positions use i - j. Reverse only the band touched by this tile.
        var distances = table.narrow(0, center - length + 1 + first, length + rows - 1).flip(0);
        var scores = Diagonals(query.narrow(2, first, rows), distances.t());
        if (key is not null) AddKeys(scores, key, distances, ct);
        return scores.div_(Math.Sqrt(width)).MoveToOuterDisposeScope();
    }

    private static Tensor Diagonals(Tensor query, Tensor distances)
    {
        using var scope = NewDisposeScope();
        var scores = query.matmul(distances).contiguous();
        long heads = scores.size(1), rows = scores.size(2), band = scores.size(3);
        long matrix = checked(rows * band);
        // Row r starts at distance rows - 1 - r. Adjacent columns are consecutive keys.
        return scores.as_strided([scores.size(0), heads, rows, band - rows + 1],
            [checked(heads * matrix), matrix, band - 1, 1], rows - 1).MoveToOuterDisposeScope();
    }

    private static void AddKeys(Tensor scores, Tensor key, Tensor distances, CancellationToken ct)
    {
        long heads = scores.size(1), rows = scores.size(2), length = scores.size(3), width = key.size(3);
        var keys = key.squeeze(0).transpose(0, 1);
        var windows = distances.unfold(0, rows, 1);
        // A window is a view. Even if the BLAS backend packs it, its temporary storage
        // plus the two score tiles fits one score plane or the smallest single key.
        long columns = Math.Max(1L, checked(length * heads) / (width + 2 * heads));
        for (long first = 0; first < length; first += columns)
        {
            ct.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            long count = Math.Min(columns, length - first);
            var bias = keys.narrow(0, first, count).bmm(windows.narrow(0, first, count));
            scores.narrow(-1, first, count).add_(bias.flip(-1).permute(1, 2, 0).unsqueeze(0));
        }
    }
}
