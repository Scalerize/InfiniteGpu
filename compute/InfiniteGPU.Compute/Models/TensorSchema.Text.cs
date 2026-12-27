using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private void CheckActivation(string field, bool nullable = false)
    {
        if (_config.TryGetProperty(field, out var value) && (!nullable || value.ValueKind != JsonValueKind.Null) &&
            (value.ValueKind != JsonValueKind.String || !PointwiseActivation.Supports(value.GetString())))
            throw new NotSupportedException(TensorProgram.UnsupportedActivation);
    }

    private void CheckEncoderSettings()
    {
        CheckActivation("activation", nullable: true);
        CheckActivation("hidden_act");
        if (_config.TryGetProperty("position_embedding_type", out var position) &&
            (position.ValueKind != JsonValueKind.String ||
             position.GetString() is not ("absolute" or "relative_key" or "relative_key_query")))
            throw new NotSupportedException("The position encoding in this model is not implemented by the text encoder.");
        if (_config.TryGetProperty("sentence_pooling", out var pooling) &&
            (pooling.ValueKind != JsonValueKind.String || pooling.GetString() is not ("cls" or "mean" or "last")))
            throw new NotSupportedException("The selected text pooling operation requires an imported graph.");
        if (_config.TryGetProperty("pair_score", out var pair) && pair.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            _config.TryGetProperty("problem_type", out var kind) && kind.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            throw new NotSupportedException(TensorProgram.Incomplete);
        CheckEncoderEpsilon();
    }

    private void CheckEncoderEpsilon()
    {
        if (_config.TryGetProperty("layer_norm_eps", out var epsilon) &&
            (epsilon.ValueKind != JsonValueKind.Number || !epsilon.TryGetDouble(out double n) ||
             !(n > 0) || !double.IsFinite(n)))
            throw new NotSupportedException(TensorProgram.Incomplete);
    }

    // The planner and the execution library accept several spellings. An
    // extra field must not silently change the worker's attention geometry.
    private void CheckEncoderAliases(bool distilled, int layers, long width, long expansion, int heads)
    {
        void Check(string name, long expected)
        {
            if (_config.TryGetProperty(name, out _) && Number(name, -1) != expected)
                throw new NotSupportedException(TensorProgram.Incomplete);
        }
        if (distilled)
        {
            Check("num_hidden_layers", layers);
            Check("num_layers", layers);
            Check("hidden_size", width);
            Check("d_model", width);
            Check("num_attention_heads", heads);
            Check("num_heads", heads);
            Check("intermediate_size", expansion);
            Check("ffn_dim", expansion);
        }
        else
        {
            Check("n_layers", layers);
            Check("dim", width);
            Check("n_heads", heads);
        }
    }

    private bool SingleSegment(string root, long width)
    {
        bool declared = _config.TryGetProperty("type_vocab_size", out _);
        int types = Number("type_vocab_size", -1);
        if (declared && types < 0) throw new NotSupportedException(TensorProgram.Incomplete);
        string name = root + "embeddings.token_type_embeddings.weight";
        if (!Has(name)) return false;
        var table = Shape(name, 2);
        if (table[1] != width || declared && (types < 1 || types > table[0]))
            throw new NotSupportedException(TensorProgram.Incomplete);
        return !declared && table[0] == 1;
    }

    private TensorProgram? Text()
    {
        if (Prefix("wte.weight") is { } stem && Has(stem + "wpe.weight") && Has(stem + "h.0.attn.c_attn.weight"))
            return LearnedPositions(stem);
        if (Has("model.embed_tokens.weight") && Has("model.layers.0.mlp.gate_proj.weight") &&
            Has("model.layers.0.self_attn.q_proj.weight") && Has("model.norm.weight"))
            return RotaryDecoder();
        if (RelativeSequence() is { } relative) return relative;
        if (LearnedSequence() is { } sequence) return sequence;
        if (Prefix("embeddings.word_embeddings.weight") is not { } root) return null;
        bool distil = Has(root + "transformer.layer.0.attention.q_lin.weight");
        bool mpnet = Has(root + "encoder.layer.0.attention.attn.q.weight");
        bool spatial = Has(root + "embeddings.x_position_embeddings.weight");
        string group = root + (distil ? "transformer.layer." : "encoder.layer.");
        string attention = distil ? ".attention." : mpnet ? ".attention.attn." : ".attention.self.";
        string queryModule = attention + (distil ? "q_lin" : mpnet ? "q" : "query");
        string query = queryModule + ".weight";
        bool relativeKeys = _config.TryGetProperty("position_embedding_type", out var positionType) &&
            positionType.ValueKind == System.Text.Json.JsonValueKind.String &&
            positionType.GetString() is "relative_key" or "relative_key_query";
        string absolute = root + "embeddings.position_embeddings.weight";
        if (!Has(group + "0" + query) || !relativeKeys && !Has(absolute)) return null;
        if (AnyEnding(".disentangled_attention.weight") || AnyEnding(".relative_attention_bias.weight") && !mpnet)
            return null;
        CheckEncoderSettings();
        int layers = Count(group, query);
        long width = Shape(group + "0" + query, 2)[0];
        string hiddenModule = distil ? ".ffn.lin1" : ".intermediate.dense";
        long expanded = Shape(group + "0" + hiddenModule + ".weight", 2)[0];
        Dimension(distil ? "n_layers" : "num_hidden_layers", layers);
        Dimension(distil ? "dim" : "hidden_size", width);
        Dimension(distil ? "hidden_dim" : "intermediate_size", expanded);
        string heads = distil ? "n_heads" : "num_attention_heads";
        Attention(heads, width);
        CheckEncoderAliases(distil, layers, width, expanded, Number(heads));
        if (relativeKeys)
        {
            string distance = attention + "distance_embedding.weight";
            long signed = Shape(group + "0" + distance, 2)[0];
            if ((signed & 1) == 0) throw new NotSupportedException(TensorProgram.Incomplete);
            Dimension("max_position_embeddings", (signed + 1) / 2);
            for (int layer = 0; layer < layers; layer++)
                Matrix(group + layer + distance, signed, width / Number(heads));
        }
        else Dimension("max_position_embeddings", Shape(absolute, 2)[0]);
        long embedding = Shape(root + "embeddings.word_embeddings.weight", 2)[1];
        if (Has(root + "embeddings_project.weight")) EncoderLinear(root + "embeddings_project", embedding, width);
        else if (embedding != width) throw new NotSupportedException(TensorProgram.Incomplete);
        EncoderNorm(root + "embeddings.LayerNorm", embedding);
        if (!relativeKeys && Shape(absolute, 2)[1] != embedding)
            throw new NotSupportedException(TensorProgram.Incomplete);
        bool singleSegment = SingleSegment(root, embedding);
        if (spatial)
            foreach (string axis in new[] { "x", "y", "w", "h" })
            {
                var table = Shape(root + "embeddings." + axis + "_position_embeddings.weight", 2);
                if (table[0] < 1001 || table[1] != embedding) throw new NotSupportedException(TensorProgram.Incomplete);
            }
        if (mpnet && !relativeKeys && Shape(root + "encoder.relative_attention_bias.weight", 2)[1] != Number(heads))
            throw new NotSupportedException(TensorProgram.Incomplete);
        for (int i = 0; i < layers; i++)
        {
            string layer = group + i;
            EncoderLinear(layer + queryModule, width, width);
            EncoderLinear(layer + attention + (distil ? "k_lin" : mpnet ? "k" : "key"), width, width);
            EncoderLinear(layer + attention + (distil ? "v_lin" : mpnet ? "v" : "value"), width, width);
            EncoderLinear(layer + (distil ? ".attention.out_lin" : mpnet ? ".attention.attn.o" : ".attention.output.dense"),
                width, width);
            EncoderNorm(layer + (distil ? ".sa_layer_norm" : mpnet ? ".attention.LayerNorm" : ".attention.output.LayerNorm"), width);
            EncoderLinear(layer + hiddenModule, width, expanded);
            EncoderLinear(layer + (distil ? ".ffn.lin2" : ".output.dense"), expanded, width);
            EncoderNorm(layer + (distil ? ".output_layer_norm" : ".output.LayerNorm"), width);
        }

        string implementation = distil ? "distilbert" : mpnet ? "mpnet" : spatial ? "layoutlm" :
            Has(root + "embeddings_project.weight") || _declared == "electra" ? "electra" :
            _declared is "roberta" or "xlm-roberta" or "camembert" ? _declared :
            Number("type_vocab_size") == 1 && Number("pad_token_id") > 0 ? "roberta" : "bert";

        var program = EncoderHeads(implementation, root, width, spatial);
        if (!singleSegment || program == null) return program;
        bool Paired(string task) =>
            task is TensorProgram.Hypothesis or "question-answering" or "document-question-answering" ||
            task == "sentence-similarity" && PairScore;
        // A V1 worker would address row 1 in a one-row segment table.
        var paired = program.Tasks.Where(Paired).Select(t => new TensorProgram.ComponentTask(t));
        return program with
        {
            ComponentTasks = paired.Concat(program.ComponentTasks).DistinctBy(t => t.Name).ToArray(),
            ReplayOnly = program.ReplayOnly.Where(t => !Paired(t)).ToArray()
        };
    }

    private TensorProgram RotaryDecoder(string stem = "model.")
    {
        string prefix = stem + "layers.";
        const string q = ".self_attn.q_proj.weight";
        int layers = Count(prefix, q);
        var embedding = Shape(stem + "embed_tokens.weight", 2);
        var width = embedding[1];
        var output = Shape(prefix + "0" + q, 2)[0];
        var kv = Shape(prefix + "0.self_attn.k_proj.weight", 2)[0];
        var expanded = Shape(prefix + "0.mlp.gate_proj.weight", 2)[0];
        Attention("num_attention_heads", output);
        var head = output / Number("num_attention_heads");
        if (kv % head != 0) throw new NotSupportedException(TensorProgram.Incomplete);
        Dimension("head_dim", head);
        Dimension("num_hidden_layers", layers);
        Dimension("num_key_value_heads", kv / head);
        Dimension("hidden_size", width);
        Dimension("intermediate_size", expanded);
        Dimension("vocab_size", embedding[0]);
        for (int i = 0; i < layers; i++)
        {
            string root = prefix + i;
            Matrix(root + q, output, width);
            Matrix(root + ".self_attn.k_proj.weight", kv, width);
            Matrix(root + ".self_attn.v_proj.weight", kv, width);
            Matrix(root + ".self_attn.o_proj.weight", width, output);
            Matrix(root + ".mlp.gate_proj.weight", expanded, width);
            Matrix(root + ".mlp.up_proj.weight", expanded, width);
            Matrix(root + ".mlp.down_proj.weight", width, expanded);
        }
        bool qkNorm = Has(prefix + "0.self_attn.q_norm.weight");
        bool projected = Has(prefix + "0.self_attn.q_proj.bias") && !Has(prefix + "0.self_attn.o_proj.bias");
        string implementation = BindResiduals(prefix, layers, checked((int)width), checked((int)head), qkNorm)
            ? ResidualNormalization.Implementation : qkNorm ? "qwen3" : projected ? "qwen2" :
            _declared == "mistral" || Number("sliding_window") > 0 && _declared != "qwen2" ? "mistral" : "llama";
        Default("tie_word_embeddings", !Has("lm_head.weight"));
        Default("attention_bias", Has(prefix + "0.self_attn.o_proj.bias"));
        Default("mlp_bias", Has(prefix + "0.mlp.up_proj.bias"));
        return Model(implementation, "text-generation");
    }
}
