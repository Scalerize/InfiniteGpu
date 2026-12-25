using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

// Composite repositories may omit fields that equal a library default. Reconstruct the dimensions
// from the actual tensors and reject contradictions before the first stage is ever scheduled.
public sealed partial class TensorSchema
{
    private TensorSchema(JsonElement component, Dictionary<string, WeightSlice> tensors)
    {
        if (component.ValueKind != JsonValueKind.Object) throw new NotSupportedException(TensorProgram.Incomplete);
        _config = component;
        _declared = component.TryGetProperty("model_type", out var type) && type.ValueKind == JsonValueKind.String
            ? type.GetString()! : "";
        _tensors = tensors;
    }

    private TensorSchema Component(string name)
    {
        if (!_config.TryGetProperty(name, out var item)) throw new NotSupportedException(TensorProgram.Incomplete);
        return new(item, _tensors);
    }

    private void Apply(string name, TensorSchema builder)
    {
        if (builder._resolved != null) Resolved[name] = builder._resolved;
    }

    private void Default(string name, JsonNode value)
    {
        if (!_config.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Null) Resolved[name] = value;
    }

    private static int SquareRoot(long size)
    {
        if (size <= 0) throw new NotSupportedException(TensorProgram.Incomplete);
        int side = checked((int)Math.Sqrt(size));
        if ((long)side * side != size) throw new NotSupportedException(TensorProgram.Incomplete);
        return side;
    }

    private TensorProgram PatchDecoder(string root)
    {
        var vision = Component("vision_config");
        var text = Component("text_config");
        string stem = root + "vision_model.", projector = root + "connector.modality_projection.proj";
        var tokenKeys = _tensors.Keys.Where(name => name.EndsWith(".embed_tokens.weight", StringComparison.Ordinal)).ToArray();
        if (tokenKeys.Length != 1) throw new NotSupportedException(TensorProgram.Incomplete);
        string language = tokenKeys[0][..^"embed_tokens.weight".Length];
        string head = Has(language + WeightLayout.Output) ? language + WeightLayout.Output : WeightLayout.Output;
        long width = vision.Patches(stem, true, allowChannelsLast: true);
        var decoder = text.RotaryDecoder(language);
        if (text._declared != decoder.Implementation) text.Resolved["model_type"] = decoder.Implementation;
        if (!text._config.TryGetProperty("tie_word_embeddings", out var tied) || tied.ValueKind == JsonValueKind.Null)
            text.Resolved["tie_word_embeddings"] = !Has(head);
        text.Resolved["tower"] = JsonSerializer.SerializeToNode(new DecoderTower(language, head), HybridModel.Options);
        var projection = Shape(projector + ".weight", 2);
        var tokens = Shape(tokenKeys[0], 2);
        if (projection[0] != tokens[1] || projection[1] % width != 0 ||
            Number("image_token_id", -1) < 0 || Number("image_token_id") >= tokens[0])
            throw new NotSupportedException(TensorProgram.Incomplete);
        int factor = SquareRoot(projection[1] / width);
        Dimension("scale_factor", factor);
        int side = SquareRoot(Shape(stem + "embeddings.position_embedding.weight", 2)[0]);
        int depth = Count(stem + "encoder.layers.", Has(stem + "encoder.layers.0.self_attn.qkv.weight")
            ? ".self_attn.qkv.weight" : ".self_attn.q_proj.weight");
        Vector(stem + "post_layernorm.weight", width);
        for (int i = 0; i < depth; ++i)
        {
            Vector(stem + $"encoder.layers.{i}.layer_norm1.weight", width);
            Vector(stem + $"encoder.layers.{i}.layer_norm2.weight", width);
        }
        var patch = Shape(stem + "embeddings.patch_embedding.weight", 4);
        var layout = new PatchPrompt(stem, projector, depth, side, factor, (int)width, (int)tokens[1],
            text.Number("max_position_embeddings"), Number("image_token_id"), patch[1] != 3, checked(side * (int)patch[2]));
        layout.Validate();
        Resolved["patch_prompt"] = JsonSerializer.SerializeToNode(layout, HybridModel.Options);
        Apply("vision_config", vision);
        Apply("text_config", text);
        return Model(_declared == "idefics3" ? "idefics3" : "smolvlm", "image-text-to-text", "video-text-to-text");
    }

    private TensorProgram CaptionDecoder()
    {
        bool qa = Has("text_encoder.embeddings.word_embeddings.weight");
        var vision = Component("vision_config");
        var text = Component("text_config");
        vision.Patches("vision_model.", false);
        var tokens = Shape("text_decoder.bert.embeddings.word_embeddings.weight", 2);
        Matrix("text_decoder.cls.predictions.decoder.weight", tokens[0], tokens[1]);
        const string query = ".attention.self.query.weight";
        int decoderDepth = Count("text_decoder.bert.encoder.layer.", query);
        if (qa && Count("text_encoder.encoder.layer.", query) != decoderDepth)
            throw new NotSupportedException(TensorProgram.Incomplete);
        text.Dimension("hidden_size", tokens[1]);
        text.Dimension("num_hidden_layers", decoderDepth);
        text.Dimension("max_position_embeddings", Shape("text_decoder.bert.embeddings.position_embeddings.weight", 2)[0]);
        text.Attention("num_attention_heads", tokens[1]);
        Apply("vision_config", vision);
        Apply("text_config", text);
        if (!_config.TryGetProperty("architectures", out var types) || types.ValueKind != JsonValueKind.Array ||
            qa != types.EnumerateArray().Any(a => a.GetString() == "BlipForQuestionAnswering"))
            Resolved["architectures"] = new JsonArray(qa ? "BlipForQuestionAnswering" : "BlipForConditionalGeneration");
        return Model("blip", qa ? "visual-question-answering" : "image-text-to-text");
    }

    private TensorProgram? DualEncoder()
    {
        bool video = Has("mit.encoder.layers.0.self_attn.q_proj.weight");
        bool sigmoid = Has("vision_model.head.probe") && Has("text_model.head.weight") && Has("logit_bias");
        if (!sigmoid && (!Has("visual_projection.weight") || !Has("text_projection.weight"))) return null;
        var vision = Component("vision_config");
        var text = Component("text_config");
        long width = vision.Patches("vision_model.", sigmoid);
        long embedding = Shape("text_model.embeddings.token_embedding.weight", 2)[1];
        text.TransformerLayers("text_model.", embedding, sigmoid);
        var position = Shape("text_model.embeddings.position_embedding.weight", 2);
        if (position[1] != embedding || !Has("logit_scale")) throw new NotSupportedException(TensorProgram.Incomplete);
        text.Dimension("max_position_embeddings", position[0]);
        if (sigmoid)
        {
            Matrix("vision_model.head.attention.in_proj_weight", 3 * width, width);
            Matrix("text_model.head.weight", width, embedding);
        }
        else
        {
            var projection = Shape("visual_projection.weight", 2);
            if (projection[1] != width) throw new NotSupportedException(TensorProgram.Incomplete);
            Matrix("text_projection.weight", projection[0], embedding);
        }
        if (video)
        {
            vision.Dimension("num_frames", Shape("mit.position_embedding", 3)[1]);
            vision.Dimension("mit_num_hidden_layers", Count("mit.encoder.layers.", ".self_attn.q_proj.weight"));
            Dimension("prompt_layers", Count("prompts_generator.decoder.", ".cross_attn.q_proj.weight"));
        }
        BindContrastive(vision, text, video, sigmoid);
        Apply("vision_config", vision);
        Apply("text_config", text);
        if (video) return Model("xclip", "zero-shot-video-classification", "video-feature-extraction");
        return Model(sigmoid ? "siglip" : "clip", "zero-shot-image-classification", "image-feature-extraction");
    }

    private long Patches(string root, bool sigmoid, bool allowChannelsLast = false)
    {
        string prefix = root + "embeddings.";
        var kernel = Shape(prefix + "patch_embedding.weight", 4);
        if (!(kernel[1] == 3 && kernel[2] == kernel[3]) &&
            !(allowChannelsLast && kernel[3] == 3 && kernel[1] == kernel[2]))
            throw new NotSupportedException(TensorProgram.Incomplete);
        var positions = Has(prefix + "position_embedding.weight")
            ? Shape(prefix + "position_embedding.weight", 2) : Shape(prefix + "position_embedding", 3);
        if (positions[^1] != kernel[0]) throw new NotSupportedException(TensorProgram.Incomplete);
        var tiles = positions[^2] - (Has(prefix + "class_embedding") ? 1 : 0);
        Dimension("patch_size", kernel[2]);
        Dimension("image_size", checked(SquareRoot(tiles) * kernel[2]));
        TransformerLayers(root, kernel[0], sigmoid);
        return kernel[0];
    }

    private void TransformerLayers(string root, long width, bool sigmoid)
    {
        string layers = root + "encoder.layers.";
        bool fused = Has(layers + "0.self_attn.qkv.weight");
        const string q = ".self_attn.q_proj.weight";
        int count = Count(layers, fused ? ".self_attn.qkv.weight" : q);
        long expanded = Shape(layers + "0.mlp.fc1.weight", 2)[0];
        Dimension("num_hidden_layers", count);
        Dimension("hidden_size", width);
        Dimension("intermediate_size", expanded);
        if (Number("num_attention_heads") == 0)
        {
            // Transformers defaults for the standard visual and text towers.
            int heads = Number("head_dim") > 0 ? checked((int)(width / Number("head_dim"))) :
                _declared switch
                {
                    "clip_text_model" or "xclip_text_model" => 8,
                    "clip_vision_model" or "xclip_vision_model" or "blip_vision_model" or "siglip_vision_model" or
                    "siglip_text_model" or "smolvlm_vision" => 12,
                    _ => throw new NotSupportedException(TensorProgram.Incomplete)
                };
            if (heads < 1 || width % heads != 0) throw new NotSupportedException(TensorProgram.Incomplete);
            Dimension("num_attention_heads", heads);
        }
        else Attention("num_attention_heads", width);
        if (sigmoid)
        {
            Default("hidden_act", "gelu_pytorch_tanh");
            Default("layer_norm_eps", 1e-6);
        }
        for (int i = 0; i < count; i++)
        {
            string path = layers + i;
            if (fused)
            {
                Matrix(path + ".self_attn.qkv.weight", 3 * width, width);
                Matrix(path + ".self_attn.projection.weight", width, width);
            }
            else
            {
                Matrix(path + q, width, width);
                Matrix(path + ".self_attn.k_proj.weight", width, width);
                Matrix(path + ".self_attn.v_proj.weight", width, width);
                Matrix(path + ".self_attn.out_proj.weight", width, width);
            }
            Matrix(path + ".mlp.fc1.weight", expanded, width);
            Matrix(path + ".mlp.fc2.weight", width, expanded);
        }
    }
}
