using System.Numerics;
using System.Text.Json;

namespace InfiniteGPU.Compute.Planning;

public sealed record AcousticGeometry(int Stride, int Downsample, int Filters, int Channels, int Fourier = 512)
{
    internal bool Decoder { get; init; } = true;
    internal int CtcVocabulary { get; init; }

    internal static PipelineNetwork Conformer(JsonElement config)
    {
        JsonElement encoder = config.GetProperty("encoder_config");
        int Integer(string key, int fallback = 0) => encoder.TryGetProperty(key, out var item) ? item.GetInt32() : fallback;
        int layers = Integer("num_hidden_layers"), width = Integer("hidden_size"), heads = Integer("num_attention_heads");
        int stride = Integer("subsampling_conv_stride", 2), factor = Integer("subsampling_factor", 8);
        int reductions = BitOperations.Log2((uint)factor);
        int downsample = 1;
        for (int i = 0; i < reductions; ++i) downsample = checked(downsample * stride);
        string? kind = config.GetProperty("model_type").GetString();
        var geometry = new AcousticGeometry(stride, downsample, Integer("num_mel_bins"), Integer("subsampling_conv_channels"))
        {
            Decoder = kind != "parakeet_encoder",
            CtcVocabulary = kind == "parakeet_ctc" ? config.GetProperty("vocab_size").GetInt32() : 0
        };
        return new(PipelineFamily.Conformer, layers, width, Integer("intermediate_size"), heads, int.MaxValue,
            Hop: checked(downsample * 160), SampleRate: 16000, Acoustic: geometry);
    }

    internal PipelineNetwork WithProcessor(PipelineNetwork model, JsonElement processor)
    {
        if (processor.TryGetProperty("feature_extractor", out var extractor)) processor = extractor;
        int Read(string key, int fallback) => processor.TryGetProperty(key, out var v) ? v.GetInt32() : fallback;
        int rate = Read("sampling_rate", 16000), hop = Read("hop_length", 160), fft = Read("n_fft", Fourier);
        if (rate <= 0 || hop <= 0 || fft < 2 || Read("win_length", 400) > fft || Read("feature_size", Filters) != Filters)
            throw new InvalidDataException("Incompatible audio processing parameters.");
        return model with { SampleRate = rate, Hop = checked(Downsample * hop), Acoustic = this with { Fourier = fft } };
    }

    internal long[] Workspace(PipelineNetwork model, int positions, long audioBytes)
    {
        checked
        {
            long length = positions;
            long time = length * Downsample;
            long initial = (time + Stride - 1) / Stride * ((Filters + Stride - 1) / Stride) * Channels;
            var result = new long[model.Blocks];
            result[0] = audioBytes + sizeof(float) * (time * (4L * Fourier + 3L * Filters) + 3 * initial);
            long vectors = length * (16L * model.Width + 2L * model.Expansion);
            long scores = (long)WaveformGeometry.QueryRows(positions, model.Heads) * length * model.Heads;
            Array.Fill(result, sizeof(float) * WaveformConformer.AttentionWorkspace(model, positions, scores),
                1, model.Layers);
            if (Decoder) result[^1] = sizeof(float) * (CtcVocabulary > 0
                ? 5 * length * model.Width + CtcScores.Workspace(CtcVocabulary, positions) : vectors);
            return result;
        }
    }
}
