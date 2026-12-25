using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Time-delay convolutions operate in channel-first layout from the filter bank to the pooling boundary.</summary>
internal sealed class TemporalLayers(ModelWeights weights, TemporalEmbeddingGeometry shape, TemporalFilter filter)
{
    internal Tensor Features(ReadOnlySpan<float> samples, bool normalize)
    {
        using var scope = NewDisposeScope();
        string root = shape.Prefix + TemporalEmbeddingGeometry.Spectrum;
        var window = weights[root + "spectrogram.window"];
        var bank = weights[root + "mel_scale.fb"];
        var audio = tensor(samples.ToArray());
        if (normalize) audio = WaveformProcessor.Standardize(audio);
        if (filter.Preemphasis != 0)
        {
            var shifted = nn.functional.pad(audio, new long[] { 1, 0 }).narrow(0, 0, samples.Length);
            audio = audio - shifted.mul_(filter.Preemphasis);
        }
        int minimum = checked((shape.MinimumFrames - 1) * shape.Hop);
        if (samples.Length < minimum) audio = nn.functional.pad(audio, new long[] { 0, minimum - samples.Length });
        var spectrum = stft(audio, shape.Fourier, shape.Hop, window.size(0), window, center: true,
            pad_mode: PaddingModes.Reflect, normalized: false, onesided: true, return_complex: true);
        var mel = bank.transpose(0, 1).matmul(spectrum.abs().square());
        if (filter.Logarithmic) mel = (filter.Clamp ? mel.clamp_min_(filter.Guard) : mel.add_(filter.Guard)).log_();
        if (filter.Standardize)
        {
            var centered = mel - mel.mean([1], true);
            var variance = centered.square().sum([1], true).div_(mel.size(1) - 1);
            mel = centered.div_(variance.clamp_min_(filter.Guard).sqrt_().add_(1e-5));
        }
        return mel.unsqueeze(0).MoveToOuterDisposeScope();
    }

    private Tensor Conv(Tensor input, string path, int dilation = 1, bool reflect = false)
    {
        var kernel = weights[path + ".weight"];
        long pad = checked((kernel.size(2) - 1) * dilation / 2);
        if (reflect && pad > 0) input = nn.functional.pad(input, new long[] { pad, pad }, PaddingModes.Reflect);
        return nn.functional.conv1d(input, kernel, weights.Optional(path + ".bias"),
            padding: reflect ? 0 : pad, dilation: dilation, groups: input.size(1) / kernel.size(1));
    }

    private Tensor Batch(Tensor input, string path) =>
        nn.functional.batch_norm(input, weights[path + ".running_mean"], weights[path + ".running_var"],
            weights.Optional(path + ".weight"), weights.Optional(path + ".bias"), training: false);

    private Tensor Unit(Tensor input, string path, int dilation = 1) =>
        Batch(Conv(input, path + ".conv_layer", dilation).relu_(), path + ".bn");

    internal Tensor Layer(Tensor input, int index)
    {
        using var scope = NewDisposeScope();
        string encoder = shape.Prefix + "encoder.";
        int dilation = filter.Dilations[index];
        if (!shape.Residual)
        {
            string conv = $"{encoder}blocks.{3 * index}.conv";
            string norm = $"{encoder}blocks.{3 * index + 2}.norm";
            var activation = nn.functional.leaky_relu(Conv(input, conv, dilation, reflect: true), 0.01);
            return Batch(activation, norm).MoveToOuterDisposeScope();
        }
        if (index == shape.Layers - 1)
            return Unit(input, encoder + "feature_agg", dilation).MoveToOuterDisposeScope();
        string root = $"{encoder}layers.{index}";
        if (index == 0) return Unit(input, root, dilation).MoveToOuterDisposeScope();

        // The last channel group feeds the new residual. Carry earlier groups only until feature aggregation.
        int width = filter.Filters[index];
        var previous = input.narrow(1, input.size(1) - width, width);
        string group = root + ".group_tdnn_block.";
        var channels = Unit(previous, group + "0");
        var grouped = Batch(Conv(channels, group + "1", dilation).relu_(), group + "3");
        var projected = Unit(grouped, group + "4");
        string gate = root + ".se_layer.se_layer.";
        var squeeze = Batch(Conv(projected.mean([2], true), gate + "0").relu_(), gate + "2");
        var output = projected.mul_(Conv(squeeze, gate + "3").sigmoid()).add_(previous);
        return (index == 1 ? output : cat([input, output], 1)).MoveToOuterDisposeScope();
    }

    internal Tensor Pool(Tensor input)
    {
        using var scope = NewDisposeScope();
        if (shape.Attention == 0)
        {
            if (!shape.Moments) return input.mean([2]).MoveToOuterDisposeScope();
            return Moments(input, null, unbiased: true).flatten(1).MoveToOuterDisposeScope();
        }
        var context = Moments(input, null, unbiased: false).expand(-1, -1, input.size(2));
        string layer = shape.Head + "_pooling.attention_layer.";
        var hidden = Unit(cat([input, context], 1), layer + "0").tanh();
        var alpha = Conv(hidden, layer + "2").softmax(2);
        return Moments(input, alpha, unbiased: false).flatten(1).MoveToOuterDisposeScope();
    }

    internal static Tensor Moments(Tensor input, Tensor? weights, bool unbiased)
    {
        using var scope = NewDisposeScope();
        var mean = weights is null ? input.mean([2], true) : (input * weights).sum([2], true);
        var square = (input - mean).square();
        var variance = weights is null
            ? square.sum([2], true).div_(Math.Max(1L, input.size(2) - (unbiased ? 1 : 0)))
            : square.mul_(weights).sum([2], true);
        return cat([mean, variance.clamp_min_(1e-10).sqrt_()], 1).MoveToOuterDisposeScope();
    }

    internal Tensor Project(Tensor input, int index)
    {
        using var scope = NewDisposeScope();
        string root = $"{shape.Head}emb_layers.{index}.";
        if (shape.Attention != 0)
            return Conv(Batch(input.unsqueeze(2), root + "0"), root + "1").flatten(1).MoveToOuterDisposeScope();
        var projected = Batch(weights.Linear(input, root + "0"), root + "1");
        // The trained embedding is exposed before the final rectifier.
        return (index + 1 == shape.Embeddings ? projected : projected.relu_()).MoveToOuterDisposeScope();
    }
}
