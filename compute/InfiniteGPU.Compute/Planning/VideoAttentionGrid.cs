using System.Globalization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

/// <summary>A spatiotemporal rotary grid with an optional attention-based classification head.
/// No class token is inserted in the sequence. Predictor weights for masked reconstruction
/// do not participate in feature extraction or classification.</summary>
public sealed record VideoAttentionGrid(int PoolLayers, int PoolExpansion, int QueryExpansion)
{
    public const string Implementation = "rotary_video";

    internal void Validate(PatchVideoGeometry clip)
    {
        if (clip.Attention != PatchVideoAttention.Tubelets || clip.Sinusoidal || PoolLayers < 0 ||
            PoolExpansion < 0 || QueryExpansion < 0 || (PoolLayers > 0) != (PoolExpansion > 0) ||
            clip.Classes == 0 && PoolLayers != 0 || (clip.Classes > 0) != (QueryExpansion > 0))
            throw new InvalidDataException("Invalid spatiotemporal attention geometry.");
    }

    public int BlockOf(PatchVideoGeometry clip, string key)
    {
        if (key is "classifier.weight" or "classifier.bias" or "pooler.query_tokens" ||
            key.StartsWith("pooler.cross_attention_layer.", StringComparison.Ordinal))
            return clip.Classes > 0 ? clip.Blocks - 1 : PipelineNetwork.Unused;
        const string pooling = "pooler.self_attention_layers.";
        if (key.StartsWith(pooling, StringComparison.Ordinal))
            return clip.Classes == 0 ? PipelineNetwork.Unused :
                checked(1 + clip.Layers + Layer(key.AsSpan(pooling.Length), PoolLayers));
        if (!key.StartsWith(clip.Root, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        var local = key.AsSpan(clip.Root.Length);
        if (local is "embeddings.patch_embeddings.proj.weight" or "embeddings.patch_embeddings.proj.bias") return 0;
        if (local is "layernorm.weight" or "layernorm.bias") return 1 + clip.Layers;
        if (!local.StartsWith("layer.", StringComparison.Ordinal)) return PipelineNetwork.Unused;
        return 1 + Layer(local["layer.".Length..], clip.Layers);

        static int Layer(ReadOnlySpan<char> name, int count)
        {
            int end = name.IndexOf('.');
            if (end <= 0 || !int.TryParse(name[..end], NumberStyles.None, CultureInfo.InvariantCulture, out int n) ||
                (uint)n >= (uint)count) throw new InvalidDataException("Invalid attention layer index.");
            return n;
        }
    }

    public static int AttentionRows(PatchVideoGeometry model, int tile) =>
        (int)Math.Min(Math.Min(model.Tokens, tile), 2L * (model.Width / model.Heads));

    internal void Workspace(PatchVideoGeometry model, long[] bytes, int tile, bool features)
    {
        checked
        {
            long rows = Math.Min(tile, model.Tokens);
            long state = (long)model.Tokens * model.Width;
            long coefficients = (long)model.Tokens * (3 * (model.Width / model.Heads) + 3);
            long scores = 2L * AttentionRows(model, tile) * model.Tokens * model.Heads;
            var plan = HeadGroupPlan.Select(model.Tokens, model.Width, model.Heads, tile);
            long Layer(int expansion) => (coefficients + (plan.Count == 0
                ? Math.Max(state * 8 + scores, state * 2 + rows * (8L * expansion + 4L * model.Width))
                : plan.LayerElements(model.Tokens, model.Width, expansion, tile, 8))) * sizeof(float);
            Array.Fill(bytes, Layer(model.Expansion), 1, model.Layers);
            if (PoolLayers > 0) Array.Fill(bytes, Layer(PoolExpansion), model.Layers + 1, PoolLayers);
            if (features || model.Classes == 0)
            {
                bytes[^1] = FeatureMatrixFile.Workspace(state, model.Width, 2) + coefficients * sizeof(float);
                return;
            }
            long query = 2L * model.Heads * model.Tokens + 8L * QueryExpansion + 8L * model.Width;
            bytes[^1] = (6 * state + query + coefficients + 4L * model.Classes) * sizeof(float);
        }
    }
}
