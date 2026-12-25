using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    // Match operators and declared roles, even when the checkpoint was exported under a different model name.
    private CheckpointBinding? BindGrid(DecoderConfig decoder)
    {
        if (decoder.Axes == null || !_config.TryGetProperty("vision_config", out var vision) ||
            vision.ValueKind != JsonValueKind.Object || Prefix("blocks.0.attn.qkv.weight") is not { } root ||
            vision.TryGetProperty("deepstack_visual_indexes", out var extra) &&
                extra.ValueKind != JsonValueKind.Null && (extra.ValueKind != JsonValueKind.Array || extra.GetArrayLength() > 0) ||
            vision.TryGetProperty("window_size", out var windows) && windows.ValueKind is not JsonValueKind.Null)
            return null;

        bool gated = Has(root + "merger.gate_proj.weight");
        bool learned = Has(root + "pos_embed.weight");
        if (!gated && (!Has(root + "merger.linear_fc1.weight") || !Has(root + "merger.linear_fc2.weight")))
            return null;
        var config = Component("vision_config");
        int width = (int)Shape(root + "blocks.0.attn.qkv.weight", 2)[1], channels = config.Number("in_channels", 3);
        int patch = config.Number("patch_size"), temporal = config.Number("temporal_patch_size", 1);
        int merge = config.Number("spatial_merge_size");
        var stem = ConvolutionKernel.Find(_tensors, root, channels, width, [temporal, patch, patch]) ??
            throw new NotSupportedException(TensorProgram.Incomplete);
        ConvolutionKernel? downsample = null;
        int depth = Count(root + "blocks.", ".attn.qkv.weight");
        int heads = config.Number("num_heads");
        if (heads < 1 || width % heads != 0) throw new NotSupportedException(TensorProgram.Incomplete);
        bool bias = !vision.TryGetProperty("attention_bias", out var biases) || biases.GetBoolean();
        bool split = Has(root + "blocks.0.mlp.gate_proj.weight");
        int expansion = (int)Shape(root + (split ? "blocks.0.mlp.gate_proj.weight" : "blocks.0.mlp.linear_fc1.weight"), 2)[0];
        int side = 0, projection = 0;
        if (learned)
        {
            var positions = Shape(root + "pos_embed.weight", 2);
            side = SquareRoot(positions[0]);
            if (positions[1] != width) throw new NotSupportedException(TensorProgram.Incomplete);
            config.Dimension("num_position_embeddings", positions[0]);
        }
        config.Dimension("hidden_size", width);
        config.Dimension("depth", depth);
        config.Dimension("intermediate_size", expansion);
        config.Dimension("out_hidden_size", decoder.HiddenSize);
        var gatedLayers = new char[depth];
        var rmsLayers = new char[depth];
        var headNorms = new char[depth];
        for (int i = 0; i < depth; ++i)
        {
            string layer = FormattableString.Invariant($"{root}blocks.{i}.");
            bool rms = !Has(layer + "norm1.bias");
            bool headsNormalized = Has(layer + "attn.q_norm.weight");
            bool gatedLayer = Has(layer + "mlp.gate_proj.weight");
            rmsLayers[i] = rms ? '1' : '0';
            headNorms[i] = headsNormalized ? '1' : '0';
            gatedLayers[i] = gatedLayer ? '1' : '0';
            Norm(layer + "norm1", width, !rms);
            Norm(layer + "norm2", width, !rms);
            Projection(layer + "attn.qkv", checked(3 * width), width, bias);
            Projection(layer + "attn.proj", width, width, bias);
            if (headsNormalized)
            {
                Norm(layer + "attn.q_norm", width / heads, false);
                Norm(layer + "attn.k_norm", width / heads, false);
            }
            else if (Has(layer + "attn.k_norm.weight")) throw new NotSupportedException(TensorProgram.Incomplete);
            if (gatedLayer) Gated(layer + "mlp.", width, expansion, bias);
            else
            {
                Projection(layer + "mlp.linear_fc1", expansion, width);
                Projection(layer + "mlp.linear_fc2", width, expansion);
            }
        }
        if (gated)
        {
            int output = decoder.HiddenSize;
            projection = (int)Shape(root + "merger.gate_proj.weight", 2)[0];
            config.Dimension("projection_intermediate_size", projection);
            Norm(root + "post_layernorm", width, false);
            downsample = ConvolutionKernel.Find(_tensors, root, width, output, [merge, merge]) ??
                throw new NotSupportedException(TensorProgram.Incomplete);
            Projection(root + "merger.proj", output, output, false);
            Norm(root + "merger.post_projection_norm", output);
            Gated(root + "merger.", output, projection, false);
        }
        else
        {
            int merged = checked(merge * merge * width);
            Norm(root + "merger.norm", width);
            Projection(root + "merger.linear_fc1", merged, merged);
            Projection(root + "merger.linear_fc2", decoder.HiddenSize, merged);
        }

        var rope = vision.TryGetProperty("rope_parameters", out var settings) && settings.ValueKind == JsonValueKind.Object
            ? settings : vision;
        if (rope.TryGetProperty("rope_type", out var type) && type.GetString() != "axial")
            return null;
        var grid = new GridPrompt(root, decoder.Shape.LayerRoot, decoder.Shape.HeadName, depth, width,
            expansion, heads, side, patch, temporal, merge, channels, stem.Layout == KernelLayout.OutputSpatialInput,
            rope.TryGetProperty("rope_theta", out var theta) ? theta.GetDouble() : 10000,
            vision.TryGetProperty(rmsLayers.Contains('1') ? "rms_norm_eps" : "layer_norm_eps", out var eps) ?
                eps.GetDouble() : rmsLayers.Contains('1') ? 1e-5 : 1e-6,
            vision.TryGetProperty("hidden_act", out var act) ? act.GetString()! : split ? "silu" : "gelu_pytorch_tanh",
            decoder.HiddenSize, decoder.MaxPositionEmbeddings, Token("image_token_id"),
            Number("video_token_id", -1) < 0 ? null : Token("video_token_id"),
            Token(HasToken("vision_start_token_id") ? "vision_start_token_id" : "image_start_token_id"),
            Token(HasToken("vision_end_token_id") ? "vision_end_token_id" : "image_end_token_id"))
        {
            PatchProjection = stem,
            MergeProjection = downsample,
            GatedLayers = new string(gatedLayers),
            RmsLayers = new string(rmsLayers),
            NormalizedHeads = new string(headNorms),
            ProjectionExpansion = projection,
            GateLimit = vision.TryGetProperty("swiglu_limit", out var limit) && limit.ValueKind != JsonValueKind.Null ?
                limit.GetDouble() : 0,
            LoopGatePrefix = decoder.Latent?.Loop?.GatePrefix,
            TextLayers = decoder.Latent is { PredictionLayers: > 0 } ? decoder.NumHiddenLayers : 0,
            VideoDelimiters = HasToken("video_start_token_id") || HasToken("video_end_token_id")
                ? new(Token("video_start_token_id"), Token("video_end_token_id")) : null
        };
        var network = grid.Network();
        Resolved["model_type"] = GridPrompt.Implementation;
        Resolved["grid_prompt"] = JsonSerializer.SerializeToNode(grid, HybridModel.Options);
        Resolved["text_config"] = JsonSerializer.SerializeToNode(decoder, HybridModel.Options);
        string[] tasks = grid.VideoToken.HasValue ? ["text-generation", "image-text-to-text", "video-text-to-text"]
            : ["text-generation", "image-text-to-text"];
        return new(new(GridPrompt.Implementation, tasks), network, JsonSerializer.SerializeToUtf8Bytes(Resolved))
            { Decoder = decoder };

        bool HasToken(string name) => Number(name, -1) >= 0;
        int Token(string name)
        {
            int id = Number(name, -1);
            return (uint)id < (uint)decoder.VocabSize ? id : throw new NotSupportedException(TensorProgram.Incomplete);
        }

        void Norm(string name, int size, bool affine = true)
        {
            Vector(name + ".weight", size);
            if (affine) Vector(name + ".bias", size);
            else if (Has(name + ".bias")) throw new NotSupportedException(TensorProgram.Incomplete);
        }

        void Projection(string name, int rows, int columns, bool withBias = true)
        {
            Matrix(name + ".weight", rows, columns);
            if (withBias) Vector(name + ".bias", rows);
            else if (Has(name + ".bias")) throw new NotSupportedException(TensorProgram.Incomplete);
        }

        void Gated(string name, int size, int middle, bool withBias)
        {
            Projection(name + "gate_proj", middle, size, withBias);
            Projection(name + "up_proj", middle, size, withBias);
            Projection(name + "down_proj", size, middle, withBias);
        }
    }
}
