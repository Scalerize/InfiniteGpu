namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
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
        string query = attention + (distil ? "q_lin.weight" : mpnet ? "q.weight" : "query.weight");
        bool relativeKeys = _config.TryGetProperty("position_embedding_type", out var positionType) &&
            positionType.ValueKind == System.Text.Json.JsonValueKind.String &&
            positionType.GetString() is "relative_key" or "relative_key_query";
        string absolute = root + "embeddings.position_embeddings.weight";
        if (!Has(group + "0" + query) || !relativeKeys && !Has(absolute)) return null;
        if (AnyEnding(".disentangled_attention.weight") || AnyEnding(".relative_attention_bias.weight") && !mpnet)
            return null;
        int layers = Count(group, query);
        long width = Shape(group + "0" + query, 2)[0];
        string hidden = distil ? ".ffn.lin1.weight" : ".intermediate.dense.weight";
        long expanded = Shape(group + "0" + hidden, 2)[0];
        Dimension(distil ? "n_layers" : "num_hidden_layers", layers);
        Dimension(distil ? "dim" : "hidden_size", width);
        Dimension(distil ? "hidden_dim" : "intermediate_size", expanded);
        string heads = distil ? "n_heads" : "num_attention_heads";
        Attention(heads, width);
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
        for (int i = 0; i < layers; i++)
        {
            Matrix(group + i + query, width, width);
            Matrix(group + i + hidden, expanded, width);
            Matrix(group + i + attention + (distil ? "k_lin.weight" : mpnet ? "k.weight" : "key.weight"), width, width);
            Matrix(group + i + attention + (distil ? "v_lin.weight" : mpnet ? "v.weight" : "value.weight"), width, width);
        }

        string implementation = distil ? "distilbert" : mpnet ? "mpnet" : spatial ? "layoutlm" :
            Has(root + "embeddings_project.weight") || _declared == "electra" ? "electra" :
            _declared is "roberta" or "xlm-roberta" or "camembert" ? _declared :
            Number("type_vocab_size") == 1 && Number("pad_token_id") > 0 ? "roberta" : "bert";

        if (_config.TryGetProperty("pair_score", out var pair) && pair.ValueKind == System.Text.Json.JsonValueKind.True)
        {
            Matrix("classifier.weight", 1, width);
            return Model(implementation, "sentence-similarity");
        }
        var tasks = new List<string>();
        if (Has("qa_outputs.weight") && Shape("qa_outputs.weight", 2)[0] == 2)
            tasks.Add(spatial ? "document-question-answering" : "question-answering");
        if (spatial) return tasks.Count > 0 ? Model(implementation, tasks.ToArray()) : null;
        if (Has("classifier.weight") || Has("classifier.out_proj.weight"))
        {
            tasks.Add("text-classification");
            if (Has("classifier.weight")) tasks.Add("token-classification");
            tasks.Add("zero-shot-classification");
        }
        if (Has("lm_head.dense.weight") || Has("cls.predictions.transform.dense.weight") || Has("vocab_transform.weight"))
            tasks.Add("fill-mask");
        tasks.Add("feature-extraction");
        tasks.Add("sentence-similarity");
        return Model(implementation, tasks.ToArray());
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
