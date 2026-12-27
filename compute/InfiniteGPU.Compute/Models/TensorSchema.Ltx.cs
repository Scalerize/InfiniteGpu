using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    internal static PromptTower BindTextTower(JsonElement description, IReadOnlyCollection<WeightSlice> tensors)
    {
        const string prefix = DenoisingStack.Text;
        // Reuse the causal model's projection, sliding-window, residual and rotary
        // validation. An embedding-only tower never requires the language head.
        var text = new TensorSchema(description, tensors);
        if (text._declared == "gemma4_unified_text")
            return new(null, text.BindUnifiedPrompt(description, prefix));
        if (text._declared != "gemma3_text" || text.RotaryDecoder(prefix).Implementation != ResidualNormalization.Implementation)
            throw new NotSupportedException("The selected source does not describe a supported video prompt tower.");
        text.Resolved["model_type"] = ResidualNormalization.Implementation;
        text.Resolved["tie_word_embeddings"] = true;
        text.Resolved["tower"] = JsonSerializer.SerializeToNode(new DecoderTower(prefix, WeightLayout.Output), HybridModel.Options);
        var config = DecoderConfig.Parse(JsonSerializer.SerializeToUtf8Bytes(text.Resolved));
        if (config.Residuals?.QueryKeyNorm != true || config.MaxPositionEmbeddings < LtxGeometry.MaximumPrompt)
            throw new NotSupportedException("The selected encoder has an incompatible context or attention scale.");
        return new(config.BindWeights(tensors), null);
    }

    private DenoisingStack BindLtx()
    {
        var language = BindTextTower(_config.GetProperty("text_config"), _tensors.Values);
        var model = LtxDefinition.Measure(_tensors);
        var decoder = BindSubpixelVideo(model.Latents);
        int input = checked(language.HiddenSize * (language.NumHiddenLayers + 1));
        int width = model.Width, audio = model.AudioWidth;
        bool world = model.WorldChannels > 0;
        if (model.KeyframeEmbedding) Matrix("transformer.keyframes_abs_pos_embedding", 1, width);
        Connectors("video", model.Connectors, width, model.Heads);
        Connectors("audio", model.AudioConnectors, audio, model.AudioHeads);
        if (world)
        {
            VideoLinear("transformer.vjepa_patchify_proj", width, model.WorldChannels);
            Modality("transformer.world.", width, model.Heads, model.WorldChannels, "", false);
        }
        else Modality("transformer.", audio, model.AudioHeads, model.AudioChannels, "audio_", true);
        Modality("transformer.", width, model.Heads, model.Latents, "", !world);
        return new(language.NumHiddenLayers + 1, language.HiddenSize, language.Expansion, language.QueryWidth,
            language.Heads, false, DenoisingStack.Text + "embed_tokens.weight", model.Layers, width, checked(4 * width), 256)
            { Ltx = new(language, model, decoder) };

        void Connectors(string role, int count, int channels, int heads)
        {
            string root = "connectors." + role + "_connector.";
            VideoLinear("connectors." + role + "_text_proj_in", channels, input);
            Matrix(root + "learnable_registers", model.Registers, channels);
            for (int i = 0; i < count; ++i)
            {
                string layer = $"{root}transformer_blocks.{i}.";
                Attention(layer + "attn1.", channels, channels, channels, heads);
                Feed(layer, channels);
            }
        }

        void Modality(string root, int channels, int heads, int latents, string stream, bool coupled)
        {
            VideoLinear(root + stream + "proj_in", channels, latents);
            VideoLinear(root + stream + "proj_out", latents, channels);
            Matrix(root + stream + "scale_shift_table", 2, channels);
            Timing(root + stream + "time_embed", channels, 9);
            if (model.PromptTiming) Timing(root + stream + "prompt_adaln", channels, 2);
            else if (Has(root + stream + "prompt_adaln.linear.weight"))
                throw new NotSupportedException("The prompt timing must agree across streams.");
            string kind = stream.Length == 0 ? "video" : "audio";
            if (coupled)
            {
                Timing(root + "av_cross_attn_" + kind + "_scale_shift", channels, 4);
                Timing(root + "av_cross_attn_" + kind + (stream.Length == 0 ? "_a2v_gate" : "_v2a_gate"), channels, 1);
            }
            for (int i = 0; i < model.Layers; ++i)
            {
                string block = $"{root}transformer_blocks.{i}.";
                string layer = block + stream;
                Matrix(layer + "scale_shift_table", 9, channels);
                Matrix(layer + "prompt_scale_shift_table", 2, channels);
                Attention(layer + "attn1.", channels, channels, channels, heads);
                Attention(layer + "attn2.", channels, channels, channels, heads);
                if (coupled)
                {
                    Matrix(block + kind + "_a2v_cross_attn_scale_shift_table", 5, channels);
                    string name = stream.Length == 0 ? "audio_to_video_attn." : "video_to_audio_attn.";
                    Attention(block + name, channels, stream.Length == 0 ? audio : width, audio, model.AudioHeads);
                }
                Feed(layer, channels, stream.Length == 0 ? model.VideoFeedBias : model.AudioFeedBias);
            }
        }

        void Timing(string path, int channels, int count)
        {
            VideoLinear(path + ".emb.timestep_embedder.linear_1", channels, 256);
            VideoLinear(path + ".emb.timestep_embedder.linear_2", channels, channels);
            VideoLinear(path + ".linear", checked(channels * count), channels);
        }

        void Feed(string path, int channels, bool bias = true)
        {
            int expanded = checked(channels * 4);
            if (!bias)
            {
                BiasFreeVideoLinear(path + "ff.net.0.proj", expanded, channels);
                BiasFreeVideoLinear(path + "ff.net.2", channels, expanded);
                return;
            }
            VideoLinear(path + "ff.net.0.proj", expanded, channels);
            VideoLinear(path + "ff.net.2", channels, expanded);
        }

        void Attention(string path, int query, int context, int internalWidth, int heads)
        {
            VideoLinear(path + "to_q", internalWidth, query);
            VideoLinear(path + "to_k", internalWidth, context);
            VideoLinear(path + "to_v", internalWidth, context);
            VideoLinear(path + "to_out.0", query, internalWidth);
            VideoLinear(path + "to_gate_logits", heads, query);
            Vector(path + "norm_q.weight", internalWidth);
            Vector(path + "norm_k.weight", internalWidth);
        }
    }
}
