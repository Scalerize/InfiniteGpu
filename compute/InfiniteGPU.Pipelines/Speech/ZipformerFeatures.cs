using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static InfiniteGPU.Compute.Planning.ZipformerGeometry;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed class ZipformerFeatures(StageContext stage, ZipformerGeometry model, int language)
{
    private readonly ModelWeights _weights = stage.Weights;
    private readonly Tensor _window = hann_window(FrameSize, periodic: false).pow(0.85);
    private readonly Tensor _filters = MelFeatures.FilterBank(Filters, Fourier / 2 + 1,
        SampleRate, 20, SampleRate / 2 - 400, slaney: false, normalized: false, triangularMel: true);

    private Tensor Filter(ReadOnlySpan<float> samples)
    {
        using var scope = NewDisposeScope();
        // Centre frames on the half-hop. Reflect including the boundary sample, as in Kaldi with snip_edges=false.
        const int offset = (FrameSize - FrameShift) / 2;
        int frames = Math.Max(MinimumFrames, checked(samples.Length + FrameShift / 2) / FrameShift);
        var padded = new float[checked((frames - 1) * FrameShift + FrameSize)];
        samples.CopyTo(padded.AsSpan(offset));
        for (int i = 0; i < offset; ++i) padded[i] = samples[Reflect(i - offset, samples.Length)];
        for (int i = offset + samples.Length; i < padded.Length; ++i) padded[i] = samples[Reflect(i - offset, samples.Length)];
        var mel = KaldiFeatures.LogMel(tensor(padded), _window, _filters, FrameSize, FrameShift, Fourier);
        return mel.transpose(0, 1).unsqueeze(0).unsqueeze(0).MoveToOuterDisposeScope();
    }

    private static int Reflect(int index, int size)
    {
        long period = 2L * size;
        long pos = (index % period + period) % period;
        return (int)(pos >= size ? period - 1 - pos : pos);
    }

    private Tensor Convolve(Tensor x, int index, int time, int frequency, int pad = 0)
    {
        using var scope = NewDisposeScope();
        string path = $"encoder_embed.conv.{index}";
        var y = nn.functional.conv2d(x, _weights[path + ".weight"], _weights[path + ".bias"],
            [time, frequency], [0, pad]);
        return ZipformerMath.Activation(y, model.Projected, right: true).MoveToOuterDisposeScope();
    }

    private Tensor Project(Tensor x)
    {
        using var scope = NewDisposeScope();
        const string prefix = "encoder_embed.convnext.";
        var depth = nn.functional.conv2d(x, _weights[prefix + "depthwise_conv.weight"],
            _weights[prefix + "depthwise_conv.bias"], [1, 1], [3, 3], groups: model.Channels);
        long frames = depth.size(2);
        int step = model.FeatureRows(frames);
        var embedding = empty(frames, model.Stacks[0].Width);
        Tensor Pointwise(Tensor source, int index)
        {
            string key = prefix + $"pointwise_conv{index}";
            return _weights.Linear(source, _weights[key + ".weight"].flatten(1), _weights[key + ".bias"]);
        }
        // Tile the expanded channels. The depthwise convolution already covers both sides of each tile.
        for (long offset = 0; offset < frames; offset += step)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            long count = Math.Min(frames - offset, step);
            var part = depth.narrow(2, offset, count).permute(0, 2, 3, 1).contiguous();
            var hidden = ZipformerMath.Activation(Pointwise(part, 1), model.Projected);
            var y = Pointwise(hidden, 2).permute(0, 1, 3, 2).add_(x.narrow(2, offset, count).transpose(1, 2));
            embedding.narrow(0, offset, count).copy_(_weights.Linear(y.reshape(count, -1), "encoder_embed.out"));
        }
        if (model.Projected) embedding.mul_(0.15);
        else ZipformerMath.BiasNorm(embedding, _weights, "encoder_embed.out_norm.");
        if (_weights.Has("lang_embed.weight")) embedding.add_(_weights["lang_embed.weight"].select(0, language));
        return embedding.MoveToOuterDisposeScope();
    }

    internal Tensor Embed(ReadOnlySpan<float> samples)
    {
        using var scope = NewDisposeScope();
        var input = Filter(samples);
        var a = Convolve(input, 0, 1, 1, 1);
        input.Dispose();
        var b = Convolve(a, model.Projected ? 3 : 4, 2, 2);
        a.Dispose();
        var c = Convolve(b, model.Projected ? 5 : 7, 1, 2);
        b.Dispose();
        return Project(c).MoveToOuterDisposeScope();
    }
}
