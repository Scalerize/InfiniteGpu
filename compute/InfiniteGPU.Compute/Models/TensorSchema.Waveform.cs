using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram WaveformEncoder(string prefix)
    {
        if (AudioFlag("add_adapter")) throw new NotSupportedException(TensorProgram.Unknown);
        string root = prefix + "encoder.layers.";
        int layers = Count(root, ".attention.q_proj.weight");
        int width = (int)Shape(root + "0.attention.q_proj.weight", 2)[0];
        int expansion = (int)Shape(root + "0.feed_forward.intermediate_dense.weight", 2)[0];
        Dimension("num_hidden_layers", layers);
        Dimension("hidden_size", width);
        Dimension("intermediate_size", expansion);
        Attention("num_attention_heads", width);
        int heads = Number("num_attention_heads");
        WaveformFrontEnd(prefix, width);

        int buckets = 0, distance = 0;
        string table = prefix + WaveformGeometry.PositionTable + ".weight";
        if (Has(table) || Has(root + "0.attention.gru_rel_pos_const"))
        {
            buckets = (int)Shape(table, 2)[0];
            Matrix(table, buckets, heads);
            Dimension("num_buckets", buckets);
            distance = Number("max_bucket_distance", 800);
            if (buckets < 4 || buckets % 2 != 0 || distance <= buckets / 4)
                throw new NotSupportedException(TensorProgram.Incomplete);
        }
        for (int i = 0; i < layers; i++)
        {
            string layer = $"{root}{i}.";
            foreach (string projection in new[] { "q_proj", "k_proj", "v_proj", "out_proj" })
                SequenceProjection(layer + "attention." + projection, width, width);
            SequenceProjection(layer + "feed_forward.intermediate_dense", expansion, width);
            SequenceProjection(layer + "feed_forward.output_dense", width, expansion);
            SequenceNorm(layer + "layer_norm", width);
            SequenceNorm(layer + "final_layer_norm", width);
            if (buckets == 0) continue;
            SequenceProjection(layer + "attention.gru_rel_pos_linear", 8, width / heads);
            var constant = Shape(layer + "attention.gru_rel_pos_const", 4);
            if (!constant.AsSpan().SequenceEqual([1L, heads, 1, 1]))
                throw new NotSupportedException(TensorProgram.Incomplete);
        }
        return WaveformHeads(prefix, width, layers, AudioFlag("do_stable_layer_norm"), buckets, distance);
    }

    private TensorProgram WaveformHeads(string prefix, int width, int layers, bool stable,
        int buckets = 0, int distance = 0, WaveformConformer? conformer = null)
    {
        var tasks = new List<string>();
        int vocabulary = 0;
        if (Has("lm_head.weight"))
        {
            vocabulary = (int)Shape("lm_head.weight", 2)[0];
            SequenceProjection("lm_head", vocabulary, width);
            Dimension("vocab_size", vocabulary);
            tasks.Add("automatic-speech-recognition");
        }
        var head = AudioClassifier(width, layers, allowFrameHead: true);
        if (head.Labels > 0) tasks.Add("audio-classification");
        tasks.Add("audio-feature-extraction");
        var geometry = new WaveformGeometry(prefix, stable, head.Weighted,
            buckets, distance, vocabulary, head.Projection, head.Labels) { Conformer = conformer };
        Resolved[WaveformGeometry.Property] = geometry.Write();
        return Model(buckets > 0 ? "wavlm" : _declared == "hubert" ? "hubert" : "wav2vec2", tasks.ToArray());
    }

    private void WaveformFrontEnd(string prefix, int width, bool convolutionalPositions = true)
    {
        string convolutions = prefix + "feature_extractor.conv_layers.";
        int layers = Count(convolutions, ".conv.weight");
        int[] channels = new int[layers], kernels = new int[layers];
        if (!_config.TryGetProperty("conv_stride", out var strides) || strides.ValueKind != JsonValueKind.Array ||
            strides.GetArrayLength() != layers) throw new NotSupportedException(TensorProgram.Incomplete);
        string normalization = _config.TryGetProperty("feat_extract_norm", out var value) ? value.GetString() ?? "" : "group";
        if (normalization is not ("group" or "layer")) throw new NotSupportedException(TensorProgram.Unknown);
        for (int i = 0; i < layers; i++)
        {
            string layer = $"{convolutions}{i}.";
            var shape = Shape(layer + "conv.weight", 3);
            if (shape[1] != (i == 0 ? 1 : channels[i - 1]) || strides[i].ValueKind != JsonValueKind.Number ||
                !strides[i].TryGetInt32(out int stride) || stride <= 0) throw new NotSupportedException(TensorProgram.Incomplete);
            channels[i] = (int)shape[0];
            kernels[i] = (int)shape[2];
            if (Has(layer + "conv.bias")) Vector(layer + "conv.bias", channels[i]);
            if (normalization == "layer" || i == 0) SequenceNorm(layer + "layer_norm", channels[i]);
        }
        Dimensions("conv_dim", channels);
        Dimensions("conv_kernel", kernels);
        if (Has(prefix + "feature_projection.layer_norm.weight"))
            SequenceNorm(prefix + "feature_projection.layer_norm", channels[^1]);
        if (Has(prefix + "feature_projection.projection.weight"))
            SequenceProjection(prefix + "feature_projection.projection", width, channels[^1]);
        else if (width != channels[^1]) throw new NotSupportedException(TensorProgram.Incomplete);
        if (!convolutionalPositions) return;
        SequenceNorm(prefix + "encoder.layer_norm", width);
        string conv = prefix + "encoder.pos_conv_embed.conv.";
        bool plain = Has(conv + "weight");
        bool legacy = Has(conv + "weight_v");
        var kernel = Shape(conv + (plain ? "weight" : legacy ? "weight_v" : "parametrizations.weight.original1"), 3);
        if (kernel[0] != width || width % kernel[1] != 0) throw new NotSupportedException(TensorProgram.Incomplete);
        Dimension("num_conv_pos_embedding_groups", width / kernel[1]);
        Dimension("num_conv_pos_embeddings", kernel[2]);
        if (Has(conv + "bias")) Vector(conv + "bias", width);
        if (!plain)
        {
            var scale = Shape(conv + (legacy ? "weight_g" : "parametrizations.weight.original0"), 3);
            if (!scale.AsSpan().SequenceEqual([1L, 1, kernel[2]])) throw new NotSupportedException(TensorProgram.Incomplete);
        }

        void Dimensions(string key, int[] expected)
        {
            if (!_config.TryGetProperty(key, out var item)) Resolved[key] = JsonSerializer.SerializeToNode(expected);
            else if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != layers ||
                expected.Where((n, i) => item[i].ValueKind != JsonValueKind.Number || !item[i].TryGetInt32(out int actual) ||
                    n != actual).Any()) throw new NotSupportedException(TensorProgram.Incomplete);
        }
    }

    private bool AudioFlag(string name, bool fallback = false)
    {
        if (!_config.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return fallback;
        return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() :
            throw new NotSupportedException(TensorProgram.Incomplete);
    }

    private (int Projection, int Labels, bool Weighted) AudioClassifier(int width, int layers, bool allowFrameHead = false)
    {
        bool projector = Has("projector.weight");
        if (!Has("classifier.weight") || (!projector && !allowFrameHead) || Has("tdnn.0.kernel.weight")) return default;
        int projection = projector ? (int)Shape("projector.weight", 2)[0] : 0;
        int labels = (int)Shape("classifier.weight", 2)[0];
        if (projector)
        {
            SequenceProjection("projector", projection, width);
            Dimension("classifier_proj_size", projection);
        }
        SequenceProjection("classifier", labels, projector ? projection : width);
        bool weighted = Has("layer_weights");
        if (weighted) Vector("layer_weights", layers + 1);
        if (AudioFlag("use_weighted_layer_sum", weighted) != weighted) throw new NotSupportedException(TensorProgram.Incomplete);
        return (projection, labels, weighted);
    }
}
