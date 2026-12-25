using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal static class KaldiFeatures
{
    internal static Tensor LogMel(Tensor data, Tensor window, Tensor filters, int length, int hop, int size)
    {
        using var scope = NewDisposeScope();
        var frames = data.unfold(0, length, hop);
        frames = frames - frames.mean([1], true);
        var previous = cat([frames.narrow(1, 0, 1), frames.narrow(1, 0, length - 1)], 1);
        var energy = fft.rfft((frames - 0.97 * previous) * window, size).abs().square();
        var mel = filters.matmul(energy.transpose(0, 1)).clamp_min_(1.1920928955078125e-7).log_();
        return mel.MoveToOuterDisposeScope();
    }
}
