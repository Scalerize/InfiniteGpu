namespace InfiniteGPU.Compute.Models;

/// <summary>Convert scored BPE pieces to explicit token-pair ranks. The score belongs to the
/// resulting piece. Keep alternate decompositions, with Unicode-length tie breaks.</summary>
internal static class SentencePieceMerges
{
    private readonly record struct Merge(int Symbol, int Left, int Right);

    internal static void Write(TokenizerJson json, string[] tokens, float[] scores,
        Dictionary<string, int> vocabulary, CancellationToken ct)
    {
        var ids = vocabulary.GetAlternateLookup<ReadOnlySpan<char>>();
        var lengths = new HashSet<int>();
        var units = new int[tokens.Length];
        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Length > 0) lengths.Add(tokens[i].Length);
            foreach (var _ in tokens[i].EnumerateRunes()) units[i]++;
        }
        int[] widths = lengths.Order().ToArray();
        var pairs = new List<Merge>(tokens.Length);
        long minimum = 0;
        for (int id = 0; id < tokens.Length; id++)
        {
            if ((id & 1023) == 0) ct.ThrowIfCancellationRequested();
            var token = tokens[id].AsSpan();
            foreach (int split in widths)
            {
                if (split >= token.Length) break;
                if (char.IsLowSurrogate(token[split]) || !lengths.Contains(token.Length - split)) continue;
                if (!ids.TryGetValue(token[..split], out int a) || !ids.TryGetValue(token[split..], out int b)) continue;
                minimum += token.Length + 7L;
                json.CheckSize(minimum);
                pairs.Add(new(id, a, b));
            }
        }
        pairs.Sort((a, b) =>
        {
            int order = scores[b.Symbol].CompareTo(scores[a.Symbol]);
            if (order != 0) return order;
            order = units[b.Left].CompareTo(units[a.Left]);
            if (order != 0) return order;
            order = units[b.Right].CompareTo(units[a.Right]);
            return order != 0 ? order : a.Symbol.CompareTo(b.Symbol);
        });

        var writer = json.Writer;
        writer.WriteStartArray("merges");
        foreach (var pair in pairs)
        {
            json.CheckSize();
            writer.WriteStartArray();
            writer.WriteStringValue(tokens[pair.Left]);
            writer.WriteStringValue(tokens[pair.Right]);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
    }
}
