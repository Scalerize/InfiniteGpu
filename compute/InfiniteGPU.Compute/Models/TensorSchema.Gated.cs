using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram? GatedDecoder()
    {
        const string text = GatedDecoderGeometry.Language;
        if (!Has(text + "layers.0.self_attn.gate_proj.weight") ||
            !Has(text + "layers.0.post_feedforward_layernorm.weight") || !_config.TryGetProperty("text_config", out _))
            return null;

        var geometry = GatedDecoderGeometry.Read(_config);
        var matrices = new BlockMatrixIndex(_tensors.Values);
        var decoder = geometry.TextConfig;
        var shape = decoder.Shape;
        if (Count(text + "layers.", ".self_attn.q_proj.weight") != shape.Layers)
            throw new NotSupportedException(TensorProgram.Incomplete);
        Check(text + "embed_tokens", shape.Vocabulary, shape.Width);
        for (int i = 0; i < shape.Layers; i++)
        {
            string root = text + $"layers.{i}.";
            Vector(root + "input_layernorm.weight", shape.Width);
            Vector(root + "post_attention_layernorm.weight", shape.Width);
            Vector(root + "pre_feedforward_layernorm.weight", shape.Width);
            Vector(root + "post_feedforward_layernorm.weight", shape.Width);
            Check(root + "self_attn.q_proj", shape.QueryWidth, shape.Width);
            Check(root + "self_attn.k_proj", shape.KeyValueWidth, shape.Width);
            Check(root + "self_attn.v_proj", shape.KeyValueWidth, shape.Width);
            Check(root + "self_attn.gate_proj", shape.QueryWidth, shape.Width);
            Check(root + "self_attn.o_proj", shape.Width, shape.QueryWidth);
            Check(root + "mlp.gate_proj", shape.Expansion, shape.Width);
            Check(root + "mlp.up_proj", shape.Expansion, shape.Width);
            Check(root + "mlp.down_proj", shape.Width, shape.Expansion);
        }
        Vector(text + "norm.weight", shape.Width);
        Check("lm_head", shape.Vocabulary, shape.Width);
        if (geometry.VisionConfig is not { } vision) return Model(GatedDecoderGeometry.Implementation, "text-generation");

        const string tower = GatedDecoderGeometry.Vision;
        if (Count(tower + "layers.", ".attn.q_proj.weight") != vision.NumHiddenLayers)
            throw new NotSupportedException(TensorProgram.Incomplete);
        int hidden = vision.HiddenSize;
        Check(tower + "patch_embedder.patch_embedding", hidden, vision.Channels);
        Matrix(tower + "patch_embedder.position_embedding_table.weight", vision.Patches, hidden);
        Norm(tower + "ln_pre", hidden);
        for (int i = 0; i < vision.NumHiddenLayers; i++)
        {
            string root = tower + $"layers.{i}.";
            Norm(root + "norm1", hidden);
            Norm(root + "norm2", hidden);
            Check(root + "attn.q_proj", hidden, hidden, true);
            Check(root + "attn.k_proj", hidden, hidden, true);
            Check(root + "attn.v_proj", hidden, hidden, true);
            Check(root + "attn.proj", hidden, hidden, true);
            Check(root + "mlp.fc1", vision.IntermediateSize, hidden, true);
            Check(root + "mlp.fc2", hidden, vision.IntermediateSize, true);
        }
        Norm(tower + "ln_post", hidden);
        Check("model.vision_adapter.fc1", geometry.ProjectorHiddenSize, geometry.OutHiddenSize);
        Check("model.vision_adapter.fc2", geometry.ProjectorHiddenSize, geometry.ProjectorHiddenSize);
        Check("model.vision_projection", shape.Width, geometry.ProjectorHiddenSize);
        return geometry.SupportsVideo
            ? Model(GatedDecoderGeometry.Implementation, "image-text-to-text", "text-generation", "video-text-to-text")
            : Model(GatedDecoderGeometry.Implementation, "image-text-to-text", "text-generation");

        void Norm(string name, int width)
        {
            Vector(name + ".weight", width);
            Vector(name + ".bias", width);
        }

        void Check(string name, int rows, int columns, bool bias = false)
        {
            string key = name + ".weight";
            if (matrices.For(key) is { } compressed)
            {
                if (rows != compressed.Rows || columns != compressed.Columns)
                    throw new NotSupportedException(TensorProgram.Incomplete);
            }
            else Matrix(key, rows, columns);
            if (bias) Vector(name + ".bias", rows);
            else if (Has(name + ".bias")) throw new NotSupportedException(TensorProgram.Incomplete);
        }
    }
}
