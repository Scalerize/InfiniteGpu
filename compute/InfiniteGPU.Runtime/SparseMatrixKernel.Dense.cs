using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class SparseMatrixKernel
{
    // Reserve the worst-case number of entries. A block with a non-zero cell
    // stores its whole payload in row-major order. Unused trailing slots bear
    // the unique (-1, -1, +0) sentinel, never a valid matrix coordinate.
    private static void ConvertDense(SparseMatrix op, ReadOnlySpan<float> values, Span<byte> result,
        CancellationToken token)
    {
        bool transpose = op.Storage is SparseStorage.Csc or SparseStorage.Bsc;
        int height = op.BlockRows;
        int width = op.BlockColumns;
        int rows = op.Rows / height, columns = op.Columns / width;
        int count = 0;
        for (int i = 0; i < (transpose ? columns : rows); ++i)
        {
            token.ThrowIfCancellationRequested();
            for (int j = 0; j < (transpose ? rows : columns); ++j)
            {
                if ((j & 4095) == 0) token.ThrowIfCancellationRequested();
                int row = (transpose ? j : i) * height;
                int column = (transpose ? i : j) * width;
                int start = row * op.Columns + column;
                if (width == 1 && height == 1)
                {
                    if (values[start] != 0) Write(result, count++, row, column, values[start]);
                    continue;
                }

                bool nonzero = false;
                for (int r = 0; r < height && !nonzero; ++r)
                {
                    if ((r & 1023) == 0) token.ThrowIfCancellationRequested();
                    var line = values.Slice(start + r * op.Columns, width);
                    for (int k = 0; k < line.Length; )
                    {
                        if (k > 0) token.ThrowIfCancellationRequested();
                        int length = Math.Min(4096, line.Length - k);
                        if (line.Slice(k, length).ContainsAnyExcept(0f))
                        {
                            nonzero = true;
                            break;
                        }
                        k += length;
                    }
                }
                if (!nonzero) continue;
                for (int r = 0; r < height; ++r)
                    for (int c = 0; c < width; ++c)
                    {
                        if ((count & 4095) == 0) token.ThrowIfCancellationRequested();
                        Write(result, count++, row + r, column + c, values[start + r * op.Columns + c]);
                    }
            }
        }
        for (; count < values.Length; ++count)
        {
            if ((count & 4095) == 0) token.ThrowIfCancellationRequested();
            Write(result, count, -1, -1, 0);
        }
    }
}
