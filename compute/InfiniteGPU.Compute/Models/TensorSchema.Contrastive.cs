using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private void BindContrastive(TensorSchema vision, TensorSchema text, bool video, bool sigmoid)
    {
        int side = Field(vision, "image_size");
        int patch = Field(vision, "patch_size");
        int positions = checked((side / patch) * (side / patch) + (sigmoid ? 0 : 1));
        if (Has("vision_model.embeddings.class_embedding") == sigmoid) throw new NotSupportedException(TensorProgram.Incomplete);
        var image = Tower(vision, positions);
        var language = Tower(text, Field(text, "max_position_embeddings"));
        int width = image.Width;
        int projection = sigmoid ? width : checked((int)Shape("visual_projection.weight", 2)[0]);
        ImageNorm("vision_model.post_layernorm", width);
        ImageNorm("text_model.final_layer_norm", language.Width);
        if (sigmoid)
        {
            const string root = "vision_model.head.";
            if (!Shape(root + "probe", 3).AsSpan().SequenceEqual([1L, 1, width]))
                throw new NotSupportedException(TensorProgram.Incomplete);
            Vector(root + "attention.in_proj_bias", checked(3 * width));
            ImageLinear(root + "attention.out_proj", width, width);
            ImageNorm(root + "layernorm", width);
            ImageLinear(root + "mlp.fc1", image.Expansion, width);
            ImageLinear(root + "mlp.fc2", width, image.Expansion);
        }
        int frames = video ? Field(vision, "num_frames") : 1;
        var model = new ContrastiveGeometry(image, language, side, patch, frames, projection, sigmoid,
            video ? BindTemporal(vision, image, projection, frames) : null);
        model.Validate();
        Resolved["contrastive"] = JsonSerializer.SerializeToNode(model, ContrastiveGeometry.Options);

        static int Field(TensorSchema source, string name) =>
            source.Resolved[name]?.GetValue<int>() ?? throw new NotSupportedException(TensorProgram.Incomplete);
        static ContrastiveTower Tower(TensorSchema source, int length) =>
            new(Field(source, "hidden_size"), Field(source, "intermediate_size"), Field(source, "num_attention_heads"),
                Field(source, "num_hidden_layers"), length);
    }

    private TemporalIntegration BindTemporal(TensorSchema vision, ContrastiveTower image, int width, int frames)
    {
        if (!Shape("mit.position_embedding", 3).AsSpan().SequenceEqual([1L, frames, width]))
            throw new NotSupportedException(TensorProgram.Incomplete);
        int layers = Count("mit.encoder.layers.", ".self_attn.q_proj.weight");
        int prompts = Count("prompts_generator.decoder.", ".cross_attn.q_proj.weight");
        int expansion = checked((int)Shape("mit.encoder.layers.0.mlp.fc1.weight", 2)[0]);
        int promptExpansion = checked((int)Shape("prompts_generator.decoder.0.mlp.0.weight", 2)[0]);
        vision.Dimension("mit_hidden_size", width);
        vision.Dimension("mit_intermediate_size", expansion);
        for (int i = 0; i < image.Layers; ++i)
        {
            string path = $"vision_model.encoder.layers.{i}.";
            ImageLinear(path + "message_fc", image.Width, image.Width);
            ImageNorm(path + "message_ln", image.Width);
            AttentionMap(path + "message_attn.", image.Width, "out_proj");
        }
        for (int i = 0; i < layers; ++i)
        {
            string path = $"mit.encoder.layers.{i}.";
            ImageNorm(path + "layer_norm1", width);
            ImageNorm(path + "layer_norm2", width);
            AttentionMap(path + "self_attn.", width, "out_proj");
            ImageLinear(path + "mlp.fc1", expansion, width);
            ImageLinear(path + "mlp.fc2", width, expansion);
        }
        ImageNorm("prompts_visual_layernorm", image.Width);
        Matrix("prompts_visual_projection", image.Width, width);
        ImageNorm("prompts_generator.layernorm", width);
        Vector("prompts_generator.alpha", width);
        for (int i = 0; i < prompts; ++i)
        {
            string path = $"prompts_generator.decoder.{i}.";
            ImageNorm(path + "norm1", width);
            ImageNorm(path + "norm3", width);
            AttentionMap(path + "cross_attn.", width, "proj");
            ImageLinear(path + "mlp.0", promptExpansion, width);
            ImageLinear(path + "mlp.3", width, promptExpansion);
        }
        return new(layers, vision.Number("mit_num_attention_heads", 8), expansion, prompts,
            Number("prompt_num_attention_heads", 8), promptExpansion);

        void AttentionMap(string path, int size, string output)
        {
            ImageLinear(path + "q_proj", size, size);
            ImageLinear(path + "k_proj", size, size);
            ImageLinear(path + "v_proj", size, size);
            ImageLinear(path + output, size, size);
        }
    }
}
