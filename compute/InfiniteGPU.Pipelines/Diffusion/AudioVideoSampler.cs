using InfiniteGPU.Compute.Hub;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal readonly record struct LatentStreams(Tensor Video, Tensor Audio)
{
    internal LatentStreams Move() => new(Video.MoveToOuterDisposeScope(), Audio.MoveToOuterDisposeScope());
    internal void Release()
    {
        Video.Dispose();
        Audio.Dispose();
    }
}

/// <summary>Two shifted flow clocks, one denoising trajectory. The refresh noise
/// generator is shared in a defined order, independent of both initial streams.</summary>
internal sealed class AudioVideoSampler(AudioVideoSchedule schedule, int steps, float guidance, CancellationToken ct)
{
    internal LatentStreams Run(LatentStreams current, Generator refresh,
        Func<LatentStreams, float, float, int, LatentStreams> predict)
    {
        using var scope = NewDisposeScope();
        var clock = linspace(1, 0, checked(steps + 1), dtype: ScalarType.Float32);
        Tensor Shift(float shift) => (shift * clock) / (1 + (shift - 1) * clock);
        var visual = Shift(schedule.VideoShift);
        var sound = Shift(schedule.AudioShift);
        for (int i = 0; i < steps; ++i)
        {
            ct.ThrowIfCancellationRequested();
            using var iteration = NewDisposeScope();
            float v = visual[i].item<float>(), a = sound[i].item<float>();
            float videoScale = v < schedule.VideoMinimum ? 1 : v > schedule.Threshold ?
                schedule.HighNoiseGuidance : guidance;
            float audioScale = a < schedule.AudioMinimum ? 1 : schedule.AudioGuidance;
            var velocity = predict(current, v, a, 0);
            if (videoScale != 1 || audioScale != 1)
            {
                var empty = predict(current, v, a, 1);
                velocity = new(Guide(velocity.Video, empty.Video, videoScale, schedule.Rescale),
                    Guide(velocity.Audio, empty.Audio, audioScale, 0));
            }
            var video = Step(current.Video, velocity.Video, v, visual[i + 1].item<float>(), refresh);
            var audio = Step(current.Audio, velocity.Audio, a, sound[i + 1].item<float>(), refresh);
            current.Release();
            current = new LatentStreams(video, audio).Move();
        }
        return current.Move();
    }

    private static Tensor Guide(Tensor prediction, Tensor empty, float scale, double rescale)
    {
        if (scale == 1) return prediction;
        using var scope = NewDisposeScope();
        var result = empty + scale * (prediction - empty);
        if (rescale != 0)
        {
            var ratio = prediction.std() / result.std().clamp_min(1e-8);
            result = rescale * (result * ratio) + (1 - rescale) * result;
        }
        return result.MoveToOuterDisposeScope();
    }

    private Tensor Step(Tensor x, Tensor velocity, float from, float to, Generator refresh)
    {
        using var scope = NewDisposeScope();
        var clean = x - from * velocity;
        if (to == 0) return clean.MoveToOuterDisposeScope();
        var epsilon = x + (1.0 - from) * velocity;
        var noise = randn(x.shape, generator: refresh);
        double eta = schedule.Eta;
        epsilon.mul_(Math.Sqrt(1 - eta * eta)).add_(noise.mul_(eta));
        return ((1.0 - to) * clean + to * epsilon).MoveToOuterDisposeScope();
    }
}
