using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

/// <summary>A causal decoder with an independent memory of encoded rows.</summary>
public sealed record CrossAttentionGeometry(string Root, string Tokens, string Head, int SourceRows,
    int Boundary, int PrefixTokens, bool ScaleEmbedding, bool PreNorm, bool EmbeddingNorm, bool FinalNorm,
    string Biases, bool LogitBias, int PositionOffset = 0)
{
    internal const string Implementation = "cross_attention";
    public string? AutomaticPrefix { get; init; }
    public bool VariableRows { get; init; }
    public bool Sinusoidal { get; init; }
    public int HistoryTokens { get; init; }
    public RelativeDecoderProjection? Relative { get; init; }
    internal string LayerRoot => Root + (Relative == null ? "layers." : "block.");
    public string Layer(int index) => FormattableString.Invariant($"{LayerRoot}{index}.");
    [JsonIgnore] public string? SharedTable => Relative is { PerLayerBias: false } ? Layer(0) + RelativeDecoderProjection.Table : null;

    public int PrefixCalls(int chunk, bool explicitLanguage)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunk);
        int calls = 0, start = 0;
        if (AutomaticPrefix != null)
            for (int i = 1; i < AutomaticPrefix.Length; i++)
                if (AutomaticPrefix[i] == '?' && (!explicitLanguage || i != 1))
                {
                    calls += 1 + (i - start - 1) / chunk;
                    start = i;
                }
        return calls + 1 + (PrefixTokens - start - 1) / chunk;
    }

    public int PrefixProjections(bool explicitLanguage) => PrefixCalls(PrefixTokens, explicitLanguage);

    internal CrossAttentionGeometry WithPrefix(int?[] prefix, int historyTokens = 0) => this with
    {
        PrefixTokens = prefix.Length,
        HistoryTokens = historyTokens,
        AutomaticPrefix = prefix.Contains(null) ? new string(prefix.Select(id => id.HasValue ? '.' : '?').ToArray()) : null
    };

    public SourceLayout Layout(long bytes, int files, int width) =>
        SourceLayout.FromBytes(bytes, files, width, SourceRows, VariableRows);

    public int Windows(long bytes, int files, int width) => Layout(bytes, files, width).Windows;

    internal static readonly string[] Projections =
    [
        "self_attn.q_proj", "self_attn.k_proj", "self_attn.v_proj", "self_attn.out_proj",
        "encoder_attn.q_proj", "encoder_attn.k_proj", "encoder_attn.v_proj", "encoder_attn.out_proj", "fc1", "fc2",
        "self_attn_layer_norm", "encoder_attn_layer_norm", "final_layer_norm"
    ];

    internal bool HasBias(int layer, int index) => (Biases[layer] & (1 << index)) != 0;
    internal bool IsInput(string name) => name == Root + "embed_positions.weight" ||
        name.StartsWith(Root + "layernorm_embedding.", StringComparison.Ordinal);

    // The storage index accounts for every optional bias. Before it is bound,
    // the dense upper bound assumes a complete set in every layer.
    internal long BlockElements(int width, int expansion) =>
        checked(8L * width * width + 2L * width * expansion + expansion + 15L * width);

    // Both attentions use the same head interval. The output of each reduction adds
    // the bias once on the input provider. Feed-forward-only peers need just one norm.
    internal long TensorElements(TransformerShape local, bool leader, bool stream)
    {
        checked
        {
            long width = local.Width, query = local.QueryWidth, layers = local.Layers;
            bool attention = local.Heads > 0;
            long elements = (attention ? 3 : 1) * width * layers;
            if (!stream)
                elements += width * layers * (8 * query + (Relative?.Gated == true ? 3L : 2L) * local.Expansion);
            if (Relative is { } relative)
                return elements + (relative.PerLayerBias ? layers : 1L) * relative.Buckets * local.Heads;
            if (leader && LogitBias) elements += local.Vocabulary;
            foreach (int mask in Biases)
            {
                if (attention)
                {
                    // The q, k and v biases are parallel. Norms are shared by all attention peers.
                    elements += System.Numerics.BitOperations.PopCount((uint)(mask & 0x77)) * query;
                    elements += System.Numerics.BitOperations.PopCount((uint)(mask & 0xc00)) * width;
                }
                if (leader) elements += System.Numerics.BitOperations.PopCount((uint)(mask & 0x288)) * width;
                if ((mask & 0x100) != 0) elements += local.Expansion;
                if ((mask & 0x1000) != 0) elements += width;
            }
            return elements;
        }
    }

    internal void Validate(TransformerShape model)
    {
        Relative?.Validate(this);
        if (model.Absolute != null || model.Tower != null || model.Hybrid != null || model.Gated != null ||
            model.Delta != null || model.Experts != null || model.Residuals != null || model.Scaling != null ||
            model.Axes != null || model.PartialRotation != null || model.WindowPattern != null ||
            model.SlidingWindow != 0 || model.QueryKeyNorm || Relative == null && model.QueryWidth != model.Width ||
            model.KeyValueHeads != model.Heads || model.AttentionBias != (Relative == null) ||
            model.FeedForwardBias != (Relative == null) ||
            model.Tied != (Head == Tokens) || SourceRows < (VariableRows ? 2 : 1) || Boundary < 1 || PositionOffset < 0 ||
            Sinusoidal && (Relative != null || PositionOffset != 0) ||
            (uint)HistoryTokens > (uint)model.Context ||
            PositionOffset > int.MaxValue - model.Context || PrefixTokens < 1 || PrefixTokens > model.Context ||
            string.IsNullOrEmpty(Root) || string.IsNullOrEmpty(Head) || string.IsNullOrEmpty(Tokens) ||
            Root.Any(char.IsControl) || Head.Any(char.IsControl) || Tokens.Any(char.IsControl) ||
            Biases == null || Relative == null && Biases.Length != model.Layers || Biases.Any(bits => bits >> Projections.Length != 0) ||
            AutomaticPrefix is { } mask && (mask.Length != PrefixTokens || mask[0] != '.' ||
                mask.AsSpan().ContainsAnyExcept('.', '?')))
            throw new InvalidDataException("Invalid cross-attention dimensions or tensor roles.");
        _ = Windows(checked(33L + (long)SourceRows * model.Width * sizeof(float)), 1, model.Width);
    }
}
