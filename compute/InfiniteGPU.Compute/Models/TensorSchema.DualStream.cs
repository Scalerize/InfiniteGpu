using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private DenoisingStack BindDualStream(bool glyph = false)
    {
        var text = BindCausalPrompt(normalizeHeads: false);
        var (embedding, width, depth, heads, key, expansion, _) = text;
        if (depth <= DualStreamVideo.SkipLayers || text.Attention != width)
            throw new NotSupportedException(TensorProgram.Incomplete);
        var (pooled, positions, poolHeads, poolLayers, poolExpansion) = glyph
            ? BindGlyphPrompt(depth, width, key) : BindClipPrompt();

        const string transformer = "transformer.";
        const string blocks = transformer + "transformer_blocks.";
        const string shared = transformer + "single_transformer_blocks.";
        const string refinement = transformer + "context_embedder.token_refiner.refiner_blocks.";
        var patch = Shape(transformer + "x_embedder.proj.weight", 5);
        int hidden = (int)patch[0], channels = (int)patch[1], stride = (int)patch[3];
        int head = (int)Shape(blocks + "0.attn.norm_q.weight", 1)[0];
        if (patch[2] != 1 || stride != patch[4] || hidden % head != 0)
            throw new NotSupportedException(TensorProgram.Incomplete);
        int doubleLayers = Count(blocks, ".attn.to_q.weight");
        int singleLayers = glyph ? 0 : Count(shared, ".attn.to_q.weight");
        int refiners = Count(refinement, ".attn.to_q.weight");
        int expanded = checked(4 * hidden);
        Vector(transformer + "x_embedder.proj.bias", hidden);
        VideoLinear(transformer + "context_embedder.proj_in", hidden, width);
        Pair("context_embedder.time_text_embed.timestep_embedder", 256);
        Pair("context_embedder.time_text_embed.text_embedder", width);
        if (glyph)
        {
            RequireVideo(channels > 1 && channels % 2 == 1 && !Has(shared + "0.attn.to_q.weight"));
            channels = (channels - 1) / 2;
            Pair("time_embed.timestep_embedder", 256);
            BindTypedConditioning(hidden, pooled);
        }
        else
        {
            Pair("time_text_embed.timestep_embedder", 256);
            Pair("time_text_embed.guidance_embedder", 256);
            Pair("time_text_embed.text_embedder", pooled);
        }
        for (int i = 0; i < refiners; ++i)
        {
            string root = $"{refinement}{i}.";
            VideoNorm(root + "norm1", hidden);
            VideoNorm(root + "norm2", hidden);
            VideoLinear(root + "norm_out.linear", checked(2 * hidden), hidden);
            AttentionRows(root, norm: false);
            VideoLinear(root + "attn.to_out.0", hidden, hidden);
            Feed(root + "ff.");
        }
        for (int i = 0; i < doubleLayers; ++i)
        {
            string root = $"{blocks}{i}.";
            VideoLinear(root + "norm1.linear", checked(6 * hidden), hidden);
            VideoLinear(root + "norm1_context.linear", checked(6 * hidden), hidden);
            AttentionRows(root);
            AttentionRows(root, context: true);
            VideoLinear(root + "attn.to_out.0", hidden, hidden);
            VideoLinear(root + "attn.to_add_out", hidden, hidden);
            Feed(root + "ff.");
            Feed(root + "ff_context.");
        }
        for (int i = 0; i < singleLayers; ++i)
        {
            string root = $"{shared}{i}.";
            VideoLinear(root + "norm.linear", checked(3 * hidden), hidden);
            AttentionRows(root);
            VideoLinear(root + "proj_mlp", expanded, hidden);
            VideoLinear(root + "proj_out", hidden, checked(hidden + expanded));
        }
        VideoLinear(transformer + "norm_out.linear", checked(2 * hidden), hidden);
        VideoLinear(transformer + "proj_out", checked(channels * stride * stride), hidden);
        var (widths, residuals) = glyph ? BindShuffleDecoder(channels) : BindCausalDecoder(channels);
        return new(depth - DualStreamVideo.SkipLayers, width, expansion, width, heads, false, embedding,
            checked(doubleLayers + singleLayers), hidden, expanded, 256)
        {
            DualStream = new(channels, stride, head, widths, residuals, singleLayers, refiners, key,
                pooled, positions, poolHeads, poolLayers, poolExpansion) { Glyph = glyph }
        };

        void Pair(string root, int input)
        {
            VideoLinear(transformer + root + ".linear_1", hidden, input);
            VideoLinear(transformer + root + ".linear_2", hidden, hidden);
        }

        void Feed(string path)
        {
            VideoLinear(path + "net.0.proj", expanded, hidden);
            VideoLinear(path + "net.2", hidden, expanded);
        }

        void AttentionRows(string root, bool context = false, bool norm = true)
        {
            foreach (string op in new[] { "q", "k", "v" })
                VideoLinear(root + "attn." + (context ? "add_" + op + "_proj" : "to_" + op), hidden, hidden);
            if (!norm) return;
            string prefix = root + (context ? "attn.norm_added_" : "attn.norm_");
            Vector(prefix + "q.weight", head);
            Vector(prefix + "k.weight", head);
        }
    }

    private (int Width, int Positions, int Heads, int Layers, int Expansion) BindClipPrompt()
    {
        const string pool = DualStreamVideo.Pooled;
        int pooled = (int)Shape(pool + "embeddings.token_embedding.weight", 2)[1];
        int positions = (int)Shape(pool + "embeddings.position_embedding.weight", 2)[0];
        int poolHeads = Number("pooled_attention_heads");
        int poolLayers = Count(pool + "encoder.layers.", ".self_attn.q_proj.weight");
        int poolExpansion = (int)Shape(pool + "encoder.layers.0.mlp.fc1.weight", 2)[0];
        if (poolHeads < 1 || pooled % poolHeads != 0) throw new NotSupportedException(TensorProgram.Incomplete);
        Matrix(pool + "embeddings.position_embedding.weight", positions, pooled);
        VideoNorm(pool + "final_layer_norm", pooled);
        for (int i = 0; i < poolLayers; ++i)
        {
            string root = $"{pool}encoder.layers.{i}.";
            VideoNorm(root + "layer_norm1", pooled);
            VideoNorm(root + "layer_norm2", pooled);
            foreach (string op in new[] { "q_proj", "k_proj", "v_proj", "out_proj" })
                VideoLinear(root + "self_attn." + op, pooled, pooled);
            VideoLinear(root + "mlp.fc1", poolExpansion, pooled);
            VideoLinear(root + "mlp.fc2", pooled, poolExpansion);
        }
        return (pooled, positions, poolHeads, poolLayers, poolExpansion);
    }

    private (int[] Widths, int Residuals) BindCausalDecoder(int channels)
    {
        const string attention = "vae.decoder.mid_block.attentions.0.";
        if (Count("vae.decoder.mid_block.attentions.", ".to_q.weight") != 1)
            throw new NotSupportedException("The causal decoder needs one attention layer.");
        int width = (int)Shape("vae.decoder.conv_in.conv.weight", 5)[0];
        VideoFilter("vae.post_quant_conv", channels, channels, 1);
        VideoNorm(attention + "group_norm", width);
        foreach (string projection in new[] { "to_q", "to_k", "to_v", "to_out.0" })
            VideoLinear(attention + projection, width, width);
        return BindVideoDecoder(channels, "conv_shortcut.conv", "conv.conv", 5, "conv_norm_out", VideoNorm);
    }
}
