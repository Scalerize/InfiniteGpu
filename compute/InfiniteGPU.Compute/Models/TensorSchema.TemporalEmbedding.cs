using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram? TemporalEmbedding()
    {
        const string spectrum = TemporalEmbeddingGeometry.Spectrum;
        if (Prefix(spectrum + "mel_scale.fb") is not { } root ||
            Prefix("emb_layers.0.0.weight") is not { } head) return null;
        bool residual = Has(root + "encoder.feature_agg.conv_layer.weight");
        if (!residual && !Has(root + "encoder.blocks.0.conv.weight")) return null;
        if (!_config.TryGetProperty("mel_spectrogram_config", out var mel) ||
            !_config.TryGetProperty("encoder_config", out var encoder) ||
            !_config.TryGetProperty("decoder_config", out var decoder))
            throw new NotSupportedException(TensorProgram.Missing);

        var filter = ReadTemporalFilter(encoder, mel);
        int[] widths = filter.Filters;
        int layers = widths.Length;
        var bank = Shape(root + spectrum + "mel_scale.fb", 2);
        int features = (int)bank[1], fourier = Positive(mel, "n_fft"), rate = Positive(mel, "sample_rate");
        int hop = mel.TryGetProperty("n_window_stride", out var stride) && stride.ValueKind == JsonValueKind.Number
            ? stride.GetInt32() : checked((int)(mel.GetProperty("window_stride").GetDouble() * rate));
        long window = Shape(root + spectrum + "spectrogram.window", 1)[0];
        if (hop <= 0 || window > fourier || fourier / 2 + 1 != bank[0] || fourier % 2 != 0 ||
            Positive(mel, "features") != features || Positive(encoder, "feat_in") != features ||
            Positive(decoder, "feat_in") != widths[^1] || residual && layers < 3)
            throw new NotSupportedException(TensorProgram.Incomplete);

        var kernels = PositiveList(encoder, "kernel_sizes");
        if (kernels.Length != layers) throw new NotSupportedException(TensorProgram.Incomplete);
        int minimum = Math.Max(2, checked((fourier / 2 + hop) / hop + 1));
        for (int i = 0; i < layers; i++)
        {
            int input = i == 0 ? features : widths[i - 1], output = widths[i], kernel = kernels[i];
            if (kernel % 2 == 0) throw new NotSupportedException(TensorProgram.Incomplete);
            int pad = checked((kernel - 1) * filter.Dilations[i]) / 2;
            if (!residual)
            {
                string prefix = root + "encoder.blocks.";
                TemporalConvolution($"{prefix}{3 * i}.conv", output, input, kernel);
                TemporalNorm($"{prefix}{3 * i + 2}.norm", output);
                minimum = Math.Max(minimum, checked(pad + 1));
            }
            else if (i == 0) TemporalUnit(root + "encoder.layers.0", output, input, kernel);
            else if (i == layers - 1)
            {
                int aggregate = widths[1..^1].Sum();
                TemporalUnit(root + "encoder.feature_agg", output, aggregate, kernel);
            }
            else
            {
                if (input != output) throw new NotSupportedException(TensorProgram.Incomplete);
                TemporalResidual($"{root}encoder.layers.{i}.", output, kernel);
            }
        }

        string? pooling = decoder.GetProperty("pool_mode").GetString();
        int attention = 0;
        if (pooling == "attention")
        {
            string path = head + "_pooling.attention_layer.";
            attention = (int)Shape(path + "0.conv_layer.weight", 3)[0];
            TemporalUnit(path + "0", attention, checked(3 * widths[^1]), 1);
            TemporalConvolution(path + "2", widths[^1], attention, 1);
        }
        else if (pooling is not ("xvector" or "tap")) throw new NotSupportedException(TensorProgram.Unknown);
        bool moments = pooling != "tap";
        int peak = widths.Max();
        int outputWidth = checked(widths[^1] * (moments ? 2 : 1));
        int embeddings = Count(head + "emb_layers.", attention > 0 ? ".1.weight" : ".0.weight");
        filter = filter with { ProjectionWidths = new int[embeddings] };
        for (int i = 0; i < embeddings; i++)
        {
            string prefix = $"{head}emb_layers.{i}.";
            if (attention > 0)
            {
                TemporalNorm(prefix + "0", outputWidth);
                int projection = (int)Shape(prefix + "1.weight", 3)[0];
                TemporalConvolution(prefix + "1", projection, outputWidth, 1);
                outputWidth = projection;
            }
            else
            {
                int projection = (int)Shape(prefix + "0.weight", 2)[0];
                SequenceProjection(prefix + "0", projection, outputWidth);
                TemporalNorm(prefix + "1", projection);
                outputWidth = projection;
            }
            filter.ProjectionWidths[i] = outputWidth;
            peak = Math.Max(peak, outputWidth);
        }

        var shape = new TemporalEmbeddingGeometry(root, head, layers, embeddings, features, widths[^1], peak,
            outputWidth, rate, hop, fourier, minimum, residual, moments, attention);
        // Only mathematical embeddings are supported. Omit the downstream identity labels and classifier.
        Resolved.Clear();
        Resolved["model_type"] = TemporalEmbeddingGeometry.Implementation;
        Resolved[TemporalEmbeddingGeometry.Implementation] = JsonSerializer.SerializeToNode(shape, TemporalEmbeddingGeometry.Options);
        Resolved["filter"] = JsonSerializer.SerializeToNode(filter, TemporalEmbeddingGeometry.Options);
        return Model(TemporalEmbeddingGeometry.Implementation, "audio-feature-extraction");
    }

    private static TemporalFilter ReadTemporalFilter(JsonElement encoder, JsonElement mel)
    {
        int[] widths = PositiveList(encoder, "filters"), dilations = PositiveList(encoder, "dilations");
        if (widths.Length != dilations.Length) throw new NotSupportedException(TensorProgram.Incomplete);
        string? mode = mel.GetProperty("log_zero_guard_type").GetString();
        string? normalize = mel.GetProperty("normalize").GetString();
        float guard = mel.GetProperty("log_zero_guard_value").GetSingle();
        float emphasis = mel.GetProperty("preemph").ValueKind == JsonValueKind.Null ? 0 : mel.GetProperty("preemph").GetSingle();
        if (mode is not ("clamp" or "add") || normalize is not (null or "per_feature") ||
            !float.IsFinite(guard) || guard <= 0 || !float.IsFinite(emphasis) || mel.GetProperty("exact_pad").GetBoolean() ||
            Positive(mel, "frame_splicing") != 1 || mel.GetProperty("mag_power").GetDouble() != 2)
            throw new NotSupportedException(TensorProgram.Unknown);
        return new(widths, dilations, emphasis, guard, mode == "clamp", mel.GetProperty("log").GetBoolean(), normalize != null);
    }

    private static int Positive(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int n) && n > 0 ? n : throw new NotSupportedException(TensorProgram.Incomplete);

    private static int[] PositiveList(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
            throw new NotSupportedException(TensorProgram.Incomplete);
        return value.EnumerateArray().Select(v =>
            v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) && n > 0 ? n :
                throw new NotSupportedException(TensorProgram.Incomplete)).ToArray();
    }
}
