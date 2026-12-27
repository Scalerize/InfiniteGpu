using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Models;

/// <summary>Prompt features include the embeddings and each subsequent residual state.
/// A shared attention state travels only across boundaries which still need it.</summary>
public sealed record PromptTower(DecoderConfig? Causal, UnifiedPrompt? Unified)
{
    [JsonIgnore] public int NumHiddenLayers => Causal?.NumHiddenLayers ?? Unified!.Layers.Length;
    [JsonIgnore] public int HiddenSize => Causal?.HiddenSize ?? Unified!.HiddenSize;
    [JsonIgnore] public int Heads => Causal?.Shape.Heads ?? Unified!.Heads;
    [JsonIgnore] public int Expansion => Causal?.Shape.Expansion ?? Unified!.Layers.Max(l => l.Expansion);
    [JsonIgnore] public int QueryWidth => Causal?.Shape.QueryWidth ?? checked(Heads * Unified!.Layers.Max(l => l.HeadWidth));
    [JsonIgnore] public double EmbeddingScale => Causal?.Residuals!.EmbeddingScale ?? Math.Sqrt(HiddenSize);

    public long Fields(int done) => checked((done + 1L) * HiddenSize +
        (Unified?.Live(done).Sum(l => 2L * l.HeadWidth * l.KeyHeads) ?? 0L));
}

public sealed record UnifiedPrompt(int HiddenSize, int Heads, int Window, double Epsilon, UnifiedLayer[] Layers)
{
    public IEnumerable<UnifiedLayer> Live(int done) =>
        Layers.Where((layer, index) => index == layer.Source && index < done && done <= layer.LastConsumer);
}

public sealed record UnifiedLayer(bool Sliding, int HeadWidth, int KeyHeads, bool KeyEqualsValue,
    int Source, int LastConsumer, int Expansion, double Theta, double Factor, int Pairs);
