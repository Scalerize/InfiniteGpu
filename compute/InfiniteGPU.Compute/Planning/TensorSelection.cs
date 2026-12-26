using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

/// <summary>One ranking on the input provider per indexed attention layer. A shared
/// layer reuses the preceding decision locally, without another exchange.</summary>
public readonly record struct TensorSelection(GroupedKeyIndex Index, int Layers)
{
    public static TensorSelection? For(TransformerShape model) => model switch
    {
        { Latent: { Index: { } index } mla } => new(index, mla.Pattern.AsSpan().Count('i')),
        { Delta: { Index: { } index } delta } => new(index, delta.Pattern.AsSpan().Count('i')),
        _ => null
    };

    // A lower bound for a batch without individual lengths. It is exact for a single
    // sequence. The unfinished group is always attended without transmitting an index.
    public long Bytes(long positions, int sequences = 1)
    {
        checked
        {
            long rows = Math.Max(0, positions - Index.UnrankedRows * sequences);
            return rows * Index.SelectedGroups * Layers * sizeof(int);
        }
    }

    public long GenerationBytes(TransformerShape model, Workload job, long prompt, long generated)
    {
        var replay = ContextReplay.For(model, job, prompt, generated);
        return checked(Bytes(prompt + generated - 1) + Bytes(replay.Positions));
    }

    internal long Elements(TransformerShape model, bool stream)
    {
        checked
        {
            long channels = Index.Channels, heads = Index.Heads;
            long elements = 2 * channels;
            if (!stream)
                elements += model.Latent is { } latent
                    ? (channels + heads) * model.Width + heads * channels * latent.QueryRank
                    : (heads + 1) * channels * model.Width;
            return elements * Layers;
        }
    }
}
