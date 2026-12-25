namespace InfiniteGPU.Compute.Planning;

/// <summary>Ordered encoder windows. A non-terminal text window consumes one fewer token
/// to make room for EOS. Speech windows have a fixed number of padded source rows.</summary>
public readonly record struct SourceLayout(int Windows, int LastRows)
{
    internal const int FileHeader = 9;
    internal const int TensorHeader = 24; // count, scalar type, rank, shape [1, rows, width]

    public static SourceLayout ForTokens(int tokens, int limit)
    {
        if (tokens < 1 || limit < 2) throw new InvalidDataException("A text encoder needs a nonempty context.");
        int windows = tokens <= limit ? 1 : 2 + (tokens - limit - 1) / (limit - 1);
        return new(windows, tokens - (windows - 1) * (limit - 1));
    }

    /// <summary>Only visible output IDs consume the shared item budget. Earlier EOS tokens
    /// free their remaining allowance for the following windows.</summary>
    public static int OutputTokens(int remainingTokens, int remainingWindows)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(remainingWindows);
        if (remainingTokens < remainingWindows)
            throw new InvalidDataException(FormattableString.Invariant(
                $"This input requires at least {remainingWindows} output tokens, one per encoder window."));
        return remainingTokens / remainingWindows;
    }

    internal static SourceLayout FromBytes(long bytes, int files, int width, int limit, bool variable)
    {
        if (limit < (variable ? 2 : 1) || files < 1 || width < 1 || bytes <= (long)FileHeader * files)
            throw new InvalidDataException("Invalid encoder activation size.");
        long row = sizeof(float) * (long)width;
        long stride = checked(TensorHeader + (long)limit * row);
        long payload = bytes - (long)FileHeader * files;
        long windows = 1 + (payload - 1) / stride;
        long final = payload - (windows - 1) * stride - TensorHeader;
        if (windows < files || windows > int.MaxValue || final <= 0 || final % row != 0 ||
            (!variable && final / row != limit) || windows > 1 && variable && final / row < 2)
            throw new InvalidDataException("Incomplete encoder activation windows.");
        return new((int)windows, (int)(final / row));
    }

    public int Rows(int index, int limit)
    {
        if ((uint)index >= (uint)Windows || LastRows < 1 || LastRows > limit)
            throw new ArgumentOutOfRangeException(nameof(index));
        return index + 1 == Windows ? LastRows : limit;
    }

    public long Bytes(int width, int limit, int files)
    {
        if (Windows < 1 || width < 1 || LastRows < 1 || LastRows > limit || files < 1 || files > Windows)
            throw new ArgumentOutOfRangeException(nameof(files));
        checked
        {
            long rows = (Windows - 1L) * limit + LastRows;
            return (long)FileHeader * files + (long)TensorHeader * Windows + rows * width * sizeof(float);
        }
    }
}
