using static InfiniteGPU.Compute.Planning.WaveformConformer;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed class StackedMelFeatures(WaveformProcessor processor)
{
    private readonly Tensor _window = hann_window(Window, periodic: false).pow(0.85);
    private readonly Tensor _filters = MelFeatures.FilterBank(processor.Bands, Fourier / 2 + 1,
        processor.SamplingRate, 20, processor.SamplingRate / 2, slaney: false, normalized: false, triangularMel: true);

    internal Tensor Transform(Tensor input)
    {
        using var scope = NewDisposeScope();
        var mel = KaldiFeatures.LogMel(input * 32768, _window, _filters, Window, Step, Fourier);
        long frames = mel.size(1);
        if (processor.DoNormalizePerMelBins)
        {
            // A rounded mean can turn a silent window into a spurious nonzero feature.
            mel.sub_(mel.mean([1], true, ScalarType.Float64).to_type(mel.dtype));
            var variance = mel.square().sum([1], true).div_(Math.Max(1L, frames - 1));
            mel.div_(variance.add_(1e-7).sqrt_());
        }
        long count = frames / processor.Stride;
        return mel.narrow(1, 0, count * processor.Stride).transpose(0, 1)
            .reshape(1, count, -1).MoveToOuterDisposeScope();
    }
}
