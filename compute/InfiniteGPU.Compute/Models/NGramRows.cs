namespace InfiniteGPU.Compute.Models;

/// <summary>Maps a sequence to global row numbers using the immutable lookup indices stored
/// in the checkpoint. The model's EOS fills unavailable history at segment boundaries.</summary>
public sealed class NGramRows
{
    private readonly PerLayerEmbedding _layout;
    private readonly long[] _multipliers;
    private readonly int[] _offsets;
    private readonly int[] _sizes;

    public NGramRows(PerLayerEmbedding layout, ReadOnlySpan<long> multipliers, ReadOnlySpan<long> offsets,
        ReadOnlySpan<long> sizes)
    {
        if (multipliers.Length != layout.Order || offsets.Length != layout.Heads || sizes.Length != layout.Heads)
            throw new InvalidDataException("Invalid n-gram index lengths.");
        _layout = layout;
        _multipliers = multipliers.ToArray();
        _offsets = new int[offsets.Length];
        _sizes = new int[sizes.Length];
        int end = 0;
        for (int i = 0; i < sizes.Length; ++i)
        {
            if (offsets[i] != end || sizes[i] <= 0 || sizes[i] > layout.Rows - end)
                throw new InvalidDataException("Invalid n-gram head range.");
            _offsets[i] = end;
            _sizes[i] = (int)sizes[i];
            end += _sizes[i];
        }
        foreach (long multiplier in multipliers)
            if (multiplier <= 0 || (multiplier & 1) == 0)
                throw new InvalidDataException("Invalid n-gram multiplier.");
    }

    /// <summary>High 32 bits are the physical row. Low 32 bits retain the output position
    /// so the caller may order the reads without changing the order of the features.</summary>
    public void Fill(ReadOnlySpan<int> tokens, ReadOnlySpan<int> previous, Span<long> rows, CancellationToken ct) =>
        Fill(tokens, previous, rows, [], ct);

    /// <summary>Compute ordered row indices on the leader without an intermediate sort buffer.</summary>
    public void Fill(ReadOnlySpan<int> tokens, ReadOnlySpan<int> previous, Span<int> rows, CancellationToken ct) =>
        Fill(tokens, previous, [], rows, ct);

    private void Fill(ReadOnlySpan<int> tokens, ReadOnlySpan<int> previous, Span<long> ordered,
        Span<int> indices, CancellationToken ct)
    {
        if (ordered.Length + indices.Length != (long)tokens.Length * _layout.Heads || previous.Length >= _layout.Order)
            throw new ArgumentException("Incompatible n-gram history or output.");
        int cursor = 0;
        for (int i = 0; i < tokens.Length; ++i)
        {
            ct.ThrowIfCancellationRequested();
            ArgumentOutOfRangeException.ThrowIfNegative(tokens[i]);
            long mixed = checked(tokens[i] * _multipliers[0]);
            bool segment = true;
            int head = 0;
            for (int distance = 1; distance < _layout.Order; ++distance)
            {
                int position = i - distance;
                int prior = !segment || position < -previous.Length ? _layout.EndToken :
                    position < 0 ? previous[previous.Length + position] : tokens[position];
                if (prior < 0) throw new InvalidDataException("Invalid n-gram history.");
                if (prior == _layout.EndToken) segment = false;
                mixed ^= checked(prior * _multipliers[distance]);
                for (int j = 0; j < _layout.HeadsPerOrder; ++j, ++head)
                {
                    long row = _offsets[head] + mixed % _sizes[head];
                    if (indices.IsEmpty) ordered[cursor] = (row << 32) | (uint)cursor;
                    else indices[cursor] = (int)row;
                    ++cursor;
                }
            }
        }
    }
}
