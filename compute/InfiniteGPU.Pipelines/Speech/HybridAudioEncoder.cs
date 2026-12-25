using System.Text.Json;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Log-mel spectrogram, separable stride-eight front end and causal hybrid audio layers.</summary>
internal sealed class HybridAudioEncoder(StageContext stage, HybridGeometry model, string prefix = "model.")
{
    private readonly ModelWeights _weights = stage.Weights;
    private readonly HybridStack _encoder = new(stage.Weights, prefix + "audio_encoder.lfm.", model);

    internal static HybridAudioFilter ReadFilter(string directory)
    {
        string file = Path.Combine(directory, HybridAudioFilter.Processor);
        bool standalone = !File.Exists(file);
        if (standalone) file = Path.Combine(directory, HybridAudioFilter.Standalone);
        if (!File.Exists(file)) return new();
        using var stream = File.OpenRead(file);
        using var metadata = JsonDocument.Parse(stream);
        return HybridAudioFilter.Read(metadata.RootElement, standalone);
    }

    internal Tensor Embed()
    {
        var filter = ReadFilter(stage.Model);
        int capacity = WaveformBudget.ContextSamples(model.Positions, filter.EncoderStride, filter.Fourier, filter.HopLength);
        int maximum = HybridAudioFilter.InputWindow(stage.Limits.SpeechFrameTile, filter.EncoderStride,
            filter.Fourier, filter.HopLength);
        using var samples = WaveformSource.Open(stage, filter.SamplingRate, maximum, capacity);
        return Embed(samples, filter);
    }

    internal Tensor Embed(float[] samples)
    {
        using var source = new WaveformSource(samples);
        return Embed(source, ReadFilter(stage.Model));
    }

    private Tensor Embed(WaveformSource samples, HybridAudioFilter filter)
    {
        using var scope = NewDisposeScope();
        int frames = filter.Frames(samples.Length);
        int stride = filter.EncoderStride, tokens = (frames - 1) / stride + 1;
        if (tokens > model.Positions) throw new InvalidDataException("The audio exceeds the encoder context.");
        string stem = prefix + "audio_encoder.downsample.";
        long channels = _weights[stem + "conv_in.weight"].size(0);
        if (filter.FeatureSize % stride != 0 ||
            filter.FeatureSize / stride * channels != _weights[stem + "lin_out.weight"].size(1))
            throw new InvalidDataException("Audio filters and downsampling channels do not match.");
        var window = hann_window(filter.WinLength);
        var bank = MelFeatures.FilterBank(filter.FeatureSize, filter.Fourier / 2 + 1,
            filter.SamplingRate, 0, filter.SamplingRate / 2d);
        var result = empty(tokens, model.Width);
        int tile = Math.Max(1, stage.Limits.SpeechFrameTile / stride);
        for (int first = 0; first < tokens; first += tile)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var block = NewDisposeScope();
            int count = Math.Min(tile, tokens - first);
            // Three centred 3x3, stride-two kernels have radius seven. One preceding output interval
            // covers the left context. The final eight input columns already cover the right context.
            int start = Math.Max(first - 1, 0) * stride;
            int stop = (int)Math.Min(frames, (long)(first + count) * stride);
            int length = checked(filter.Fourier + (stop - start - 1) * filter.HopLength);
            int offset = checked(start * filter.HopLength);
            var input = new float[length];
            int actual = Math.Min(length, samples.Length - offset);
            if (actual > 0) samples.Read(offset, actual).CopyTo(input);
            var spectrum = stft(tensor(input), filter.Fourier, filter.HopLength, filter.WinLength, window,
                center: false, normalized: false, onesided: true, return_complex: true);
            var mel = bank.matmul(spectrum.abs().square()).log10().clamp_min_(filter.LogFloor)
                .add_(filter.NormalizationOffset).div_(filter.NormalizationDivisor);
            var x = Downsample(mel.unsqueeze(0).unsqueeze(0), stem, channels);
            result.narrow(0, first, count).copy_(x.narrow(0, first - start / stride, count));
        }
        return result.MoveToOuterDisposeScope();
    }

    private Tensor Downsample(Tensor x, string stem, long channels)
    {
        using var scope = NewDisposeScope();
        Tensor Conv(Tensor input, string name, int stride, long groups)
        {
            int pad = stride - 1;
            return F.conv2d(input, _weights[stem + name + ".weight"], _weights[stem + name + ".bias"],
                [stride, stride], [pad, pad], groups: groups);
        }
        var a = F.silu(Conv(x, "conv_in", 2, 1), inplace: true);
        var b = F.silu(Conv(Conv(a, "conv_mid", 2, channels), "lin_mid", 1, 1), inplace: true);
        a.Dispose();
        var c = F.silu(Conv(Conv(b, "conv_end", 2, channels), "lin_end", 1, 1), inplace: true);
        var linear = _weights[stem + "lin_out.weight"].squeeze(2);
        return _weights.Linear(c.flatten(1, 2).squeeze(0).transpose(0, 1), linear, _weights[stem + "lin_out.bias"])
            .MoveToOuterDisposeScope();
    }

    internal Tensor Transform(Tensor x, LayerRange layers) =>
        _encoder.TransformCausal(x, layers, stage.Limits.PrefillChunkTokens, stage.Cancellation);

    internal Tensor Project(Tensor x)
    {
        using var scope = NewDisposeScope();
        string head = prefix + "audio_projector.";
        var normalized = _weights.Norm(_encoder.FinalNorm(x), head + "layer_norm", 1e-5);
        var hidden = F.gelu(_weights.Linear(normalized, head + "linear_1"));
        return _weights.Linear(hidden, head + "linear_2").MoveToOuterDisposeScope();
    }
}
