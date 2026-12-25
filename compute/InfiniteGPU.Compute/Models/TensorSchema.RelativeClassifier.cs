using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram? RelativeSequence()
    {
        const string query = ".layer.0.SelfAttention.q.weight";
        const string bias = ".layer.0.SelfAttention.relative_attention_bias.weight";
        if (Prefix("encoder.block.0" + query) is not { } root) return null;
        bool paired = Has(root + "decoder.block.0.layer.1.EncDecAttention.q.weight");

        var projection = Shape(root + "encoder.block.0" + query, 2);
        var table = Shape(root + "encoder.block.0" + bias, 2);
        int hidden = (int)projection[0], width = (int)projection[1], buckets = (int)table[0], heads = (int)table[1];
        int positions = Number("max_position_embeddings", Number("n_positions", int.MaxValue));
        int encoder = Count(root + "encoder.block.", query);
        int decoder = paired ? Count(root + "decoder.block.", query) : 0;
        bool individual = Has(root + "encoder.block.1" + bias) || paired && Has(root + "decoder.block.1" + bias);
        if (heads < 1 || hidden % heads != 0 || buckets < 4 || Number("relative_attention_max_distance", 128) <= buckets / 2)
            throw new NotSupportedException(TensorProgram.Incomplete);
        Dimension("d_model", width);
        Dimension("d_kv", hidden / heads);
        Dimension("relative_attention_num_buckets", buckets);
        Dimension("num_heads", heads);
        Dimension("num_layers", encoder);
        Dimension("max_position_embeddings", positions);
        Dimension("encoder_layers", encoder);
        Dimension("encoder_attention_heads", heads);
        Resolved["scalable_attention"] = individual;

        var vocabulary = SequenceVocabulary(root, width, paired);
        const string dense = "encoder.block.0.layer.1.DenseReluDense.";
        bool gated = Has(root + dense + "wi_0.weight");
        int expansion = (int)Shape(root + dense + (gated ? "wi_0.weight" : "wi.weight"), 2)[0];
        if (gated && (!_config.TryGetProperty("feed_forward_proj", out var function) || function.ValueKind != JsonValueKind.String))
            throw new NotSupportedException(TensorProgram.Incomplete);
        Dimension("d_ff", expansion);
        Dimension("encoder_ffn_dim", expansion);
        Stack(root + "encoder.", encoder, false);
        string type = individual ? "umt5" : _declared == "mt5" ? "mt5" : "t5";
        Resolved["sequence_positions"] = new SequencePositions(root, 0, true).Write();
        if (!paired) return Model(type, "feature-extraction", "sentence-similarity");
        Dimension("num_decoder_layers", decoder);
        Dimension("decoder_layers", decoder);
        Dimension("decoder_attention_heads", heads);
        Dimension("decoder_ffn_dim", expansion);
        Stack(root + "decoder.", decoder, true);
        if (ClassificationHead() is not { } head)
        {
            if (Has("lm_head.weight")) Matrix("lm_head.weight", vocabulary.Target, width);
            return Model(type, "text2text-generation", "feature-extraction", "sentence-similarity");
        }
        if (vocabulary.Source != vocabulary.Target) throw new NotSupportedException(TensorProgram.Incomplete);
        var geometry = new SequenceClassifierGeometry(root, head, 0, true,
            (int)Shape(head + "dense.weight", 2)[0], (int)Shape(head + "out_proj.weight", 2)[0])
            { RelativeWidth = hidden, PerLayerBias = individual, Gated = gated };
        return ClassifierTasks(geometry, width);

        void Stack(string prefix, int count, bool cross)
        {
            Vector(prefix + "final_layer_norm.weight", width);
            for (int i = 0; i < count; i++)
            {
                string layer = $"{prefix}block.{i}.layer.";
                if (i == 0 || individual) Matrix(layer + "0.SelfAttention.relative_attention_bias.weight", buckets, heads);
                Project(layer + "0.", "SelfAttention");
                if (cross) Project(layer + "1.", "EncDecAttention");
                string feed = layer + (cross ? "2." : "1.");
                Vector(feed + "layer_norm.weight", width);
                string mlp = feed + "DenseReluDense.";
                if (gated)
                {
                    Matrix(mlp + "wi_0.weight", expansion, width);
                    Matrix(mlp + "wi_1.weight", expansion, width);
                }
                else Matrix(mlp + "wi.weight", expansion, width);
                Matrix(mlp + "wo.weight", width, expansion);
            }
        }

        void Project(string path, string name)
        {
            Vector(path + "layer_norm.weight", width);
            Matrix(path + name + ".q.weight", hidden, width);
            Matrix(path + name + ".k.weight", hidden, width);
            Matrix(path + name + ".v.weight", hidden, width);
            Matrix(path + name + ".o.weight", width, hidden);
        }
    }
}
