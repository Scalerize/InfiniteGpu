using InfiniteGPU.Compute.Hub;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class LtxVideoModel
{
    public override Tensor Denoise(Tensor[] conditioning, Generator generator)
    {
        if (_geometry.WorldChannels == 0) return base.Denoise(conditioning, generator);
        var (state, result) = RenderWorld(conditioning, generator);
        state.Dispose();
        return result;
    }

    internal (Tensor State, Tensor Video) RenderWorld(Tensor[] conditioning, Generator generator)
    {
        using var scope = NewDisposeScope();
        _prompts.Check(conditioning);
        using var weights = Stage.Weights.Component("transformer", Stage.MultiBlockStage);
        int steps = Stage.Limits.DiffusionSteps, rate = Stage.Limits.DiffusionFramesPerSecond;
        long tokens = checked((long)Frames * Height * Width);
        if (rate < 1 || steps < 1 || _geometry.WorldChannels < 2)
            throw new InvalidDataException("Invalid world-state trajectory.");
        var model = new LtxDenoiser(weights, _geometry, Stage.Limits.PrefillChunkTokens, Stage.Cancellation);
        var noise = randn([1, tokens, _geometry.WorldChannels], generator: generator);
        var state = Sphere(noise);
        var grid = model.StatePositions(Frames, Height, Width, Codec.TemporalCompressionRatio,
            Codec.SpatialCompressionRatio, rate, false);
        var times = StateTimes(tokens, _geometry.WorldChannels, steps);
        for (int i = 0; i < steps; ++i)
        {
            using var step = NewDisposeScope();
            var velocity = model.WorldPrediction(state, null, conditioning[0], grid, times[i]);
            var next = SphericalStep(state, velocity, times[i + 1] - times[i]);
            state.Dispose();
            state = next.MoveToOuterDisposeScope();
        }
        state = Sphere(state);
        // Each phase has a separate generator seeded with the same request.
        using var render = new Generator(unchecked((ulong)generator.initial_seed()), CPU);
        var latent = randn([1, tokens, _geometry.Latents], generator: render);
        var positions = model.StatePositions(Frames, Height, Width, Codec.TemporalCompressionRatio,
            Codec.SpatialCompressionRatio, rate, true);
        var levels = Sigmas(steps, LtxSchedule.Shift(tokens));
        for (int i = 0; i < steps; ++i)
        {
            using var step = NewDisposeScope();
            float sigma = levels[i];
            var clean = model.WorldPrediction(latent, state, conditioning[0], positions, sigma);
            latent.add_(((latent - clean) / sigma) * (levels[i + 1] - sigma));
        }
        var result = latent.transpose(1, 2).reshape(LatentShape);
        return (state.MoveToOuterDisposeScope(), result.MoveToOuterDisposeScope());
    }

    private static float[] StateTimes(long tokens, int channels, int steps)
    {
        float factor = (float)Math.Sqrt(tokens * (double)channels / 4096);
        var times = new float[checked(steps + 1)];
        for (int i = 0; i < steps; ++i)
        {
            float t = (float)((steps - i) / (double)steps);
            times[i] = factor * t / (1 + (factor - 1) * t);
        }
        return times;
    }

    // Spherical integration from the WorldFlow reference. Work in float32 so
    // short updates remain stable when their angular velocity approaches zero.
    private static Tensor Sphere(Tensor x)
    {
        var centred = x - x.mean([-1L], keepdim: true);
        return Math.Sqrt(x.size(-1)) * centred / centred.square().sum(-1, keepdim: true).sqrt().clamp_min(1e-12);
    }

    private static Tensor Tangent(Tensor velocity, Tensor point)
    {
        var centred = velocity - velocity.mean([-1L], keepdim: true);
        var scale = point.square().sum(-1, keepdim: true).clamp_min(1.17549435e-38);
        return centred - (centred * point).sum(-1, keepdim: true) / scale * point;
    }

    private static Tensor SphericalStep(Tensor state, Tensor velocity, float delta)
    {
        var point = Sphere(state);
        var v = Tangent(Tangent(velocity, state), point);
        var angle = delta * v.square().sum(-1, keepdim: true).sqrt() / Math.Sqrt(state.size(-1));
        var small = angle.abs().lt(1e-3);
        var squared = angle.square();
        var ratio = where(small, 1 - squared / 6 + squared.square() / 120,
            angle.sin() / angle.masked_fill(small, 1.0));
        return Sphere(angle.cos() * point + delta * ratio * v);
    }
}
