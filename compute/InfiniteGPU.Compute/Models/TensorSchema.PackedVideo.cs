using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private DenoisingStack BindPackedVideo()
    {
        const string model = "transformer.", decoder = "vae.decoder.";
        const string blocks = model + "transformer_blocks.", refiner = model + "token_refiner.refiner_blocks.";
        var prompt = BindCausalPrompt(normalizeHeads: true);
        bool direct = Has(decoder + "feature_expand.weight");
        int channels = direct
            ? checked((int)Shape(model + "proj_out.weight", 2)[0]) / (PackedGeometry.Patch * PackedGeometry.Patch)
            : (int)Shape(decoder + "proj_in.weight", 2)[1];
        int audio = (int)Shape(model + "audio_proj_in.weight", 2)[1];
        int width = (int)Shape(model + "proj_in.weight", 2)[0];
        bool stacked = Has(blocks + "0.attn.qkv_proj.weight");
        int query = (int)Shape(blocks + "0.attn.to_out.0.weight", 2)[1];
        int headWidth = (int)Shape(blocks + "0.attn.norm_q.weight", 1)[0];
        int expansion = (int)Shape(blocks + "0.ff.net.2.weight", 2)[1];
        int layers = Count(blocks, ".attn.to_out.0.weight");
        int refiners = Count(refiner, ".attn.to_out.0.weight");
        bool sampled = Has(model + "adaln_t_table");
        var time = Shape(model + (sampled ? "adaln_t_table" : "time_embedder.linear_1.weight"), 2);
        int clock = sampled ? (int)time[1] : (int)Shape(model + "time_embedder.linear_2.weight", 2)[0];
        if (prompt.Depth <= PackedGeometry.Readout || query % headWidth != 0 || headWidth % 8 != 0 ||
            sampled && (!stacked || time[0] < 2) || !sampled && (time[1] < 2 || time[1] % 2 != 0) ||
            layers < 1 || refiners < 1)
            throw new NotSupportedException("Invalid causal readout, packed sequence or time embedding.");
        var transformer = new PackedGeometry(channels, audio, width, expansion, layers, refiners, query / headWidth,
            headWidth, sampled ? 0 : (int)time[1], sampled ? 0 : (int)time[0], clock, stacked,
            sampled ? (int)time[0] : 0);
        int patch = checked(channels * PackedGeometry.Patch * PackedGeometry.Patch);
        VideoLinear(model + "proj_in", width, patch);
        VideoLinear(model + "audio_proj_in", width, audio);
        VideoLinear(model + "context_embedder", width, prompt.Width);
        if (!sampled)
        {
            VideoLinear(model + "time_embedder.linear_1", transformer.TimeHidden, transformer.Frequency);
            VideoLinear(model + "time_embedder.linear_2", clock, transformer.TimeHidden);
        }
        Vector(model + "token_refiner.final_norm.weight", width);
        for (int i = 0; i < refiners; ++i)
            PackedResidual($"{refiner}{i}.", width, expansion, query, headWidth, stacked: stacked);
        for (int i = 0; i < layers; ++i)
        {
            string root = $"{blocks}{i}.";
            VideoLinear(root + "adaln_proj.linear", checked(18 * width), clock);
            PackedResidual(root, width, expansion, query, headWidth, stacked: stacked);
        }
        Vector(model + "norm_out.norm.weight", width);
        VideoLinear(model + "norm_out.linear", checked(2 * width), clock);
        VideoLinear(model + "audio_proj_out", audio, width);
        VideoLinear(model + "proj_out", patch, width);

        int attention = Number("decoder_heads");
        var memory = Shape(decoder + "register_tokens", 3);
        int dim = (int)memory[2];
        int depth = Count(decoder + "transformer_blocks.", direct ? ".attn.qkv_proj.weight" : ".attn.to_q.weight");
        int hidden = (int)Shape(decoder + "transformer_blocks.0.ff.net.2.weight", 2)[1];
        if (depth < 1 || memory[0] != 1 || attention < 1 || dim % (8L * attention) != 0)
            throw new NotSupportedException("Invalid causal patch decoder.");
        var codec = new PatchDecoder(depth, dim, attention, hidden, (int)memory[1]) { DirectPixels = direct };
        if (direct)
        {
            if (!sampled || Has(decoder + "proj_in.weight") || Has("vae.post_quant_conv.weight"))
                throw new NotSupportedException("A direct decoder requires a single pruned readout.");
            VideoLinear(model + "dwd_norm_out.linear", checked(2 * width), clock);
            VideoLinear(decoder + "feature_expand", checked(dim * PackedGeometry.Patch * PackedGeometry.Patch), width);
            VideoLinear(decoder + "first_frame_proj_out", Planning.PatchDecoder.Pixels / Planning.PatchDecoder.Temporal, dim);
        }
        else
        {
            VideoFilter("vae.post_quant_conv", channels, channels, 1);
            VideoLinear(decoder + "proj_in", dim, channels);
        }
        for (int i = 0; i < depth; ++i)
            PackedResidual($"{decoder}transformer_blocks.{i}.", dim, hidden, dim, dim / attention, decoder: true,
                stacked: direct);
        VideoNorm(decoder + "norm_out", dim);
        VideoLinear(decoder + "proj_out", Planning.PatchDecoder.Pixels, dim);
        return new(PackedGeometry.Readout, prompt.Width, prompt.Expansion, prompt.Attention, prompt.Heads, false,
            prompt.Embedding, layers, width, expansion, clock)
        {
            Packed = new(transformer, codec, prompt.Key, prompt.Depth)
        };
    }

    private void PackedResidual(string root, int width, int hidden, int query, int headWidth, bool decoder = false,
        bool stacked = false)
    {
        Vector(root + "norm1.weight", width);
        Vector(root + "norm2.weight", width);
        if (decoder)
        {
            Vector(root + "scale1", width);
            Vector(root + "scale2", width);
        }
        else
        {
            Vector(root + "attn.norm_q.weight", headWidth);
            Vector(root + "attn.norm_k.weight", headWidth);
        }
        if (stacked)
        {
            if (Has(root + "attn.to_q.weight") || Has(root + "attn.to_k.weight") || Has(root + "attn.to_v.weight"))
                throw new NotSupportedException("Ambiguous attention projections.");
            Linear("attn.qkv_proj", checked(3 * query), width);
        }
        else
            foreach (string op in new[] { "q", "k", "v" }) Linear("attn.to_" + op, query, width);
        Linear("attn.to_out.0", width, query);
        Linear("ff.net.0.proj", checked(2 * hidden), width);
        Linear("ff.net.2", width, hidden);

        void Linear(string layer, int output, int input)
        {
            if (decoder) VideoLinear(root + layer, output, input);
            else BiasFreeVideoLinear(root + layer, output, input);
        }
    }
}
