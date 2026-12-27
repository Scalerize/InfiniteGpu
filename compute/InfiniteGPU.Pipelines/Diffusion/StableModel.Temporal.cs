using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class StableModel
{
    private Tensor DenoiseTemporal(ModelWeights weights, NoiseSchedule scheduler, Tensor text, Generator random)
    {
        if (!_unet.Temporal || _unet.InChannels != _vae.LatentChannels)
            throw new InvalidDataException("The U-Net does not accept a video latent.");
        using var scope = NewDisposeScope();
        bool recurrent = _unet.ConditioningLayers > 0;
        // Conditioned training uses eight previous frames. The standard 3D U-Net
        // attends over its entire clip. Neither path splits correlated frames across workers.
        int window = recurrent ? TemporalUnetLayout.Window : size.Frames;
        var latents = empty(LatentShape);
        Tensor? previous = null;
        for (int first = 0; first < size.Frames; first += window)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var clip = NewDisposeScope();
            int frames = Math.Min(window, size.Frames - first);
            var unet = new StableUnet(weights, _unet, frames, stage.Cancellation, stage.Limits.PrefillChunkTokens);
            long[] shape = [1, _vae.LatentChannels, frames, Height, Width];
            // caT samples an initial volume and resamples for the full DDIM schedule.
            // Preserve this step of its random stream across clip boundaries.
            if (recurrent) randn(shape, generator: random).Dispose();
            var noise = randn(shape, generator: random).squeeze(0).transpose(0, 1);
            double guidance = stage.Limits.DiffusionGuidance;
            var prompt = (guidance > 1 ? text : text.narrow(0, 1, 1)).repeat_interleave(frames, 0);
            var output = scheduler.Solve(noise, null, 0, stage.Limits.DiffusionSteps, (sample, t) =>
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                using var step = NewDisposeScope();
                if (guidance <= 1)
                    return unet.Predict(sample, t, prompt, null, previous).MoveToOuterDisposeScope();
                var pair = unet.Predict(cat([sample, sample]), t, prompt, null, previous).chunk(2);
                return (pair[0] + (pair[1] - pair[0]) * guidance).MoveToOuterDisposeScope();
            });
            var current = latents.narrow(0, first, frames);
            current.copy_(output);
            previous?.Dispose();
            previous = current.MoveToOuterDisposeScope();
        }
        return latents.MoveToOuterDisposeScope();
    }
}
