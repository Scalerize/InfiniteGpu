namespace InfiniteGPU.Compute.Planning;

/// <summary>One-way, chunked transfers of encoded positions to a decoder stage.
/// Only the causal phase returns hidden states or tokens to the leader.</summary>
public readonly record struct SourceTransfer(long Positions, long Calls, long ExtraCalls, long ExtraProjections)
{
    public static SourceTransfer For(CrossAttentionGeometry? encoder, int chunk, int sequences, int explicitLanguage = 0,
        int[]? sourceRowsByWindow = null)
    {
        if (encoder == null) return default;
        if (chunk < 1 || encoder.SourceRows < 1 || sequences < 1 || (uint)explicitLanguage > (uint)sequences)
            throw new InvalidDataException("Invalid encoder transfer dimensions.");
        // The usual prefill assumes one uninterrupted prefix. Inferring a
        // language may split it into two or more pieces, even inside one tile.
        int plain = 1 + (encoder.PrefixTokens - 1) / chunk;
        long automatic = sequences - explicitLanguage;
        long additional = automatic * (encoder.PrefixCalls(chunk, false) - plain) +
            (long)explicitLanguage * (encoder.PrefixCalls(chunk, true) - plain);
        long projections = automatic * (encoder.PrefixProjections(false) - 1) +
            (long)explicitLanguage * (encoder.PrefixProjections(true) - 1);
        if (sourceRowsByWindow == null)
            return new((long)sequences * encoder.SourceRows, sequences * (1L + (encoder.SourceRows - 1L) / chunk),
                additional, projections);
        if (!encoder.VariableRows || sourceRowsByWindow.Length != sequences)
            throw new InvalidDataException("Unexpected variable encoder lengths.");
        long rows = 0, calls = 0;
        foreach (int length in sourceRowsByWindow)
        {
            if (length < 1 || length > encoder.SourceRows) throw new InvalidDataException("Invalid encoder row count.");
            rows += length;
            calls += 1 + (length - 1) / chunk;
        }
        return new(rows, calls, additional, projections);
    }
}
