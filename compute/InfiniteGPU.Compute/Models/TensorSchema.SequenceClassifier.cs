using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram? LearnedSequence()
    {
        if (Prefix("encoder.layers.0.self_attn.q_proj.weight") is not { } root) return null;
        if (!Has(root + "decoder.layers.0.encoder_attn.k_proj.weight") ||
            !Has(root + "encoder.embed_tokens.weight") && !Has(root + "shared.weight")) return null;

        bool sinusoidal = !Has(root + "encoder.embed_positions.weight") && !Has(root + "decoder.embed_positions.weight") &&
            _config.TryGetProperty("static_position_embeddings", out var fixedPositions) && fixedPositions.ValueKind == JsonValueKind.True;
        int width = checked((int)Shape(root + "encoder.layers.0.self_attn.q_proj.weight", 2)[1]);
        int positions = Number("max_position_embeddings");
        long stored = sinusoidal ? positions : Shape(root + "encoder.embed_positions.weight", 2)[0];
        if (positions < 1 || positions > stored) throw new NotSupportedException(TensorProgram.Incomplete);
        if (!sinusoidal)
        {
            Matrix(root + "encoder.embed_positions.weight", stored, width);
            Matrix(root + "decoder.embed_positions.weight", stored, width);
        }
        Dimension("d_model", width);
        var vocabulary = SequenceVocabulary(root, width);
        SequenceStack(root + "encoder.", "encoder", width, false);
        SequenceStack(root + "decoder.", "decoder", width, true);
        bool normalize = _config.TryGetProperty("normalize_before", out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetBoolean() : Has(root + "encoder.layer_norm.weight") && Has(root + "decoder.layer_norm.weight");
        int offset = checked((int)stored - positions);
        Resolved["sequence_positions"] = new SequencePositions(root, offset, normalize, sinusoidal).Write();
        if (ClassificationHead() is not { } head)
        {
            long rows = vocabulary.Target;
            if (Has("lm_head.weight")) Matrix("lm_head.weight", rows, width);
            if (Has("proj_out.weight")) Matrix("proj_out.weight", rows, width);
            if (Has("final_logits_bias")) Matrix("final_logits_bias", 1, rows);
            return Model(_declared is "marian" or "mbart" or "pegasus" ? _declared : "bart", "text2text-generation");
        }
        if (vocabulary.Source != vocabulary.Target) throw new NotSupportedException(TensorProgram.Incomplete);
        var geometry = new SequenceClassifierGeometry(root, head, offset, normalize,
            (int)Shape(head + "dense.weight", 2)[0], (int)Shape(head + "out_proj.weight", 2)[0]);
        return ClassifierTasks(geometry, width);
    }

    private (long Source, long Target) SequenceVocabulary(string root, int width, bool decoder = true)
    {
        long source = Rows("encoder.");
        long target = decoder ? Rows("decoder.") : source;
        Dimension("vocab_size", source);
        if (decoder) Dimension("decoder_vocab_size", target);
        int eos = Number("eos_token_id", decoder ? -1 : 1);
        int start = Number("decoder_start_token_id", -1);
        if (eos < 0 || eos >= source || decoder && (eos >= target || start < 0 || start >= target))
            throw new NotSupportedException(TensorProgram.Incomplete);
        return (source, target);

        long Rows(string stack)
        {
            string tokens = root + stack + "embed_tokens.weight";
            if (!Has(tokens)) tokens = root + "shared.weight";
            long rows = Shape(tokens, 2)[0];
            Matrix(tokens, rows, width);
            return rows;
        }
    }

    private void SequenceStack(string prefix, string name, int width, bool decoder)
    {
        if (Has(prefix + "layernorm_embedding.weight")) SequenceNorm(prefix + "layernorm_embedding", width);
        if (Has(prefix + "layer_norm.weight")) SequenceNorm(prefix + "layer_norm", width);
        int layers = Count(prefix + "layers.", ".self_attn.q_proj.weight");
        Dimension(name + "_layers", layers);
        Attention(name + "_attention_heads", width);
        long expansion = Shape(prefix + "layers.0.fc1.weight", 2)[0];
        Dimension(name + "_ffn_dim", expansion);
        for (int i = 0; i < layers; i++)
        {
            string layer = $"{prefix}layers.{i}.";
            SequenceAttention(layer + "self_attn", width);
            if (decoder) SequenceAttention(layer + "encoder_attn", width);
            SequenceProjection(layer + "fc1", expansion, width);
            SequenceProjection(layer + "fc2", width, expansion);
            SequenceNorm(layer + "final_layer_norm", width);
        }
    }

    private void SequenceAttention(string path, int width)
    {
        SequenceNorm(path + "_layer_norm", width);
        SequenceProjection(path + ".q_proj", width, width);
        SequenceProjection(path + ".k_proj", width, width);
        SequenceProjection(path + ".v_proj", width, width);
        SequenceProjection(path + ".out_proj", width, width);
    }

    private void SequenceNorm(string path, int width)
    {
        Vector(path + ".weight", width);
        if (Has(path + ".bias")) Vector(path + ".bias", width);
    }

    private void SequenceProjection(string path, long output, long input)
    {
        Matrix(path + ".weight", output, input);
        if (Has(path + ".bias")) Vector(path + ".bias", output);
    }

    private string? ClassificationHead()
    {
        foreach (var marker in new[] { "classification_head.", "classifier." })
        {
            string? prefix = Prefix(marker + "out_proj.weight") ?? Prefix(marker + "dense.weight");
            if (prefix != null) return prefix + marker;
        }
        return null;
    }

    private TensorProgram ClassifierTasks(SequenceClassifierGeometry geometry, int width)
    {
        const string implementation = SequenceClassifierGeometry.Implementation;
        Resolved[implementation] = geometry.Write();
        int labels = geometry.Labels;
        SequenceProjection(geometry.Head + "dense", geometry.HeadWidth, width);
        SequenceProjection(geometry.Head + "out_proj", labels, geometry.HeadWidth);
        Dimension("num_labels", labels);
        var names = new Dictionary<int, string>();
        if (_config.TryGetProperty("id2label", out var map) && map.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in map.EnumerateObject())
            {
                if (!int.TryParse(item.Name, out int id) || id < 0 || id >= labels ||
                    item.Value.ValueKind != JsonValueKind.String || !names.TryAdd(id, item.Value.GetString()!))
                    throw new NotSupportedException(TensorProgram.Incomplete);
            }
        }
        if (_config.TryGetProperty("label2id", out var inverse) && inverse.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in inverse.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.Number || !item.Value.TryGetInt32(out int id) ||
                    id < 0 || id >= labels) throw new NotSupportedException(TensorProgram.Incomplete);
                names.TryAdd(id, item.Name);
            }
        }
        Resolved["id2label"] = JsonSerializer.SerializeToNode(names);
        bool entailment = names.Values.Any(v => v.StartsWith("entail", StringComparison.OrdinalIgnoreCase));
        bool contradiction = names.Values.Any(v => v.StartsWith("contradict", StringComparison.OrdinalIgnoreCase));
        return entailment && (contradiction || labels == 2)
            ? Model(implementation, "zero-shot-classification", "text-classification")
            : Model(implementation, "text-classification");
    }
}
