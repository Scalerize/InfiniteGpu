using InfiniteGPU.Compute.Planning;

internal static class SourceLayoutChecks
{
    internal static void Verify()
    {
        int cases = 0;
        foreach (int width in new[] { 1, 24, 384, 512 })
        foreach (int limit in new[] { 2, 3, 5, 64, 512, 2048 })
        foreach (int tokens in new[] { 1, limit - 1, limit, limit + 1, 2 * limit - 1, 2 * limit, 7 * limit + 3 })
        {
            var layout = SourceLayout.ForTokens(tokens, limit);
            int consumed = 0;
            for (int i = 0; i < layout.Windows; i++)
            {
                bool full = tokens - consumed > limit;
                int next = full ? limit - 1 : tokens - consumed;
                if (next <= 0 || layout.Rows(i, limit) != next + (full ? 1 : 0))
                    throw new InvalidDataException("A text window changed encoder positions.");
                consumed += next;
            }
            if (consumed != tokens) throw new InvalidDataException("Lost a trailing text window.");
            foreach (int files in new[] { 1, Math.Min(layout.Windows, 3), layout.Windows })
            {
                long bytes = layout.Bytes(width, limit, files);
                if (SourceLayout.FromBytes(bytes, files, width, limit, true) != layout)
                    throw new InvalidDataException("Cannot reconstruct the exact IGPA window lengths.");
                Invalid(() => SourceLayout.FromBytes(bytes - 1, files, width, limit, true));
                Invalid(() => SourceLayout.FromBytes(bytes + 1, files, width, limit, true));
                cases++;
            }
        }
        Invalid(() => SourceLayout.OutputTokens(6, 7));
        Invalid(() => SourceLayout.ForTokens(1, 1));
        Invalid(() => SourceLayout.FromBytes(9 + 2 * 24 + 6 * 4, 1, 1, 5, true));
        if (SourceLayout.OutputTokens(12, 3) != 4 || SourceLayout.OutputTokens(11, 2) != 5 ||
            SourceLayout.OutputTokens(6, 1) != 6 || SourceLayout.ForTokens(int.MaxValue, 2) != new SourceLayout(int.MaxValue - 1, 2))
            throw new InvalidDataException("Incorrect shared output budget or boundary calculation.");
        Console.WriteLine($"PASS {cases} variable encoder layouts, joined or split files and dynamic output budgets.");
    }

    private static void Invalid(Action operation)
    {
        try { operation(); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("An invalid text window was accepted.");
    }
}
