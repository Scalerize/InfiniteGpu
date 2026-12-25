using System.Text.Json.Serialization;
using InfiniteGPU.Pipelines.Runtime;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed record FilterSettings
{
    internal sealed record Processor(FilterSettings? FeatureExtractor);
    public int SamplingRate { get; init; } = 16000;
    public int HopLength { get; init; } = 160;
    public int FeatureSize { get; init; }
    [JsonPropertyName("n_fft")] public int Fft { get; init; } = 512;
    public int WinLength { get; init; } = 400;
    public float? Preemphasis { get; init; } = .97f;

    internal static FilterSettings Load(string root, int bands)
    {
        var settings = File.Exists(Path.Combine(root, "preprocessor_config.json"))
            ? Configuration.Read<FilterSettings>(root, "preprocessor_config.json")
            : File.Exists(Path.Combine(root, "processor_config.json"))
                ? Configuration.Read<Processor>(root, "processor_config.json").FeatureExtractor ?? new() : new();
        if (settings.SamplingRate < 1 || settings.HopLength <= 0 || settings.WinLength < 1 ||
            settings.WinLength > settings.Fft || settings.FeatureSize != 0 && settings.FeatureSize != bands)
            throw new InvalidDataException("Incompatible filter bank.");
        return settings with { FeatureSize = bands };
    }
}

internal sealed class ConformerFeatures(ModelWeights weights, FilterSettings filter, ConformerConfiguration config)
{
    private readonly Tensor _window = hann_window(filter.WinLength, periodic: false);
    private readonly Tensor _filters = MelFeatures.FilterBank(filter.FeatureSize, filter.Fft / 2 + 1,
        filter.SamplingRate, 0, filter.SamplingRate / 2d);

    private Tensor Normalize(ReadOnlySpan<float> samples)
    {
        using var scope = NewDisposeScope();
        int length = Math.Max(checked(2 * filter.HopLength), samples.Length);
        var emphasized = new float[length];
        emphasized[0] = samples[0];
        float coefficient = filter.Preemphasis ?? 0;
        for (int i = 1; i < samples.Length; ++i) emphasized[i] = samples[i] - coefficient * samples[i - 1];
        var spectrum = stft(tensor(emphasized), filter.Fft, filter.HopLength, filter.WinLength, _window,
            center: true, pad_mode: PaddingModes.Constant, normalized: false, onesided: true, return_complex: true);
        int valid = length / filter.HopLength;
        var power = spectrum.narrow(1, 0, valid).abs().square();
        var mel = _filters.matmul(power).add_(1f / (1 << 24)).log_();
        var centered = mel - mel.mean([1], keepdim: true);
        var features = centered.div_(mel.std(1, unbiased: true, keepdim: true).add_(1e-5));
        return features.transpose(0, 1).unsqueeze(0).unsqueeze(0).MoveToOuterDisposeScope();
    }

    private Tensor Convolve(Tensor x, int index, int stride, int groups)
    {
        string path = $"encoder.subsampling.layers.{index}";
        var kernel = weights[path + ".weight"];
        long pad = kernel.size(-1) / 2;
        return nn.functional.conv2d(x, kernel, weights.Optional(path + ".bias"), [stride, stride], [pad, pad], groups: groups);
    }

    internal Tensor Embed(ReadOnlySpan<float> samples)
    {
        using var scope = NewDisposeScope();
        var x = Normalize(samples);
        for (int i = 0; i < config.SubsamplingLayers; i++)
        {
            using var layer = NewDisposeScope();
            var y = i == 0 ? Convolve(x, 0, config.SubsamplingConvStride, 1) :
                Convolve(Convolve(x, i * 3 - 1, config.SubsamplingConvStride, config.SubsamplingConvChannels), 3 * i, 1, 1);
            x.Dispose();
            x = Neural.Activate(y, config.SubsamplerHiddenAct).MoveToOuterDisposeScope();
        }
        var encoded = weights.Linear(x.transpose(1, 2).flatten(2), "encoder.subsampling.linear");
        if (config.ScaleInput) encoded.mul_(Math.Sqrt(config.HiddenSize));
        return encoded.MoveToOuterDisposeScope();
    }
}
