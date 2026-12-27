using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed class PackedDenoiser(ModelWeights weights, PackedGeometry config, int tile, CancellationToken ct)
{
    private readonly PackedResidual _blocks = new(weights, config.Heads, tile, ct, config.Stacked);

    private sealed record Sequence(Tensor Prompt, int Sound, PartialRotation Rotation, Tensor Times, Tensor Gates)
    {
        internal long VideoStart => Prompt.size(1) + Sound;
    }

    private Sequence Prepare(Tensor prompt, int frames, int height, int width, int sound)
    {
        using var scope = NewDisposeScope();
        var hidden = weights.Linear(prompt, "context_embedder");
        for (int i = 0; i < config.Refiners; ++i)
            _blocks.Apply(hidden, $"token_refiner.refiner_blocks.{i}.");
        var text = weights.Normalize(hidden, "token_refiner.final_norm", true, PackedGeometry.Epsilon);
        int words = checked((int)text.size(1));
        int length = checked(words + sound + frames * height * width);
        var positions = new float[checked(3 * length)];
        var stamps = new long[length];
        var gates = new long[length];
        Array.Fill(gates, 1L, 0, words); // Prompt runs on the video clock.
        Array.Fill(stamps, 1L, words, sound);
        Array.Fill(gates, 5L, words, sound); // Second timestamp, third modality.
        for (int i = 0; i < words; ++i) positions[3 * i] = i;

        double scale = Math.Sqrt(height * (double)width);
        float Spatial(int i, int length) => (float)(32 * ((1 - length / scale) / 2 + i / scale));
        for (int i = 0; i < sound; ++i)
        {
            int offset = 3 * (words + i);
            positions[offset] = words + i % (sound / 2);
            positions[offset + 2] = Spatial(i < sound / 2 ? 0 : width - 1, width);
        }
        int start = 3 * (words + sound);
        int elapsed = 0;
        for (int i = 0; i < frames; ++i)
        {
            ct.ThrowIfCancellationRequested();
            for (int y = 0; y < height; ++y)
                for (int x = 0; x < width; ++x)
                {
                    positions[start++] = (float)(words + elapsed * (5.0 / 3.0));
                    positions[start++] = Spatial(y, height);
                    positions[start++] = Spatial(x, width);
                }
            elapsed = checked(elapsed + (i % PatchDecoder.PerClip == 0 ? 1 : PatchDecoder.Temporal));
        }
        var angles = PartialRotation.Create(tensor(positions).view(length, 3), config.RotaryPairs, 10000);
        angles.Cosine.MoveToOuterDisposeScope();
        angles.Sine.MoveToOuterDisposeScope();
        return new(text.MoveToOuterDisposeScope(), sound, angles, tensor(stamps).MoveToOuterDisposeScope(),
            tensor(gates).MoveToOuterDisposeScope());
    }

    private LatentStreams Predict(LatentStreams samples, Sequence sequence, float videoTime, float audioTime,
        Tensor? readout)
    {
        using var scope = NewDisposeScope();
        var clock = Time(tensor(new float[] { videoTime, audioTime }));
        var video = weights.Linear(samples.Video, "proj_in");
        var audio = weights.Linear(samples.Audio, "audio_proj_in");
        var hidden = cat([sequence.Prompt, audio, video], 1);
        for (int i = 0; i < config.Layers; ++i)
            _blocks.Apply(hidden, $"transformer_blocks.{i}.", sequence.Rotation, clock, sequence.Gates);
        if (readout is not null)
        {
            // The direct head consumes the final video rows before the ordinary
            // velocity projection. Its modulation order is scale, then shift.
            var modulation = weights.Linear(nn.functional.silu(clock.narrow(0, 0, 1)), "dwd_norm_out.linear").chunk(2, 1);
            var values = hidden.narrow(1, sequence.VideoStart, video.size(1));
            readout.copy_(nn.functional.layer_norm(values, [config.Width], eps: PackedGeometry.Epsilon)
                .mul_(1 + modulation[0]).add_(modulation[1]));
        }
        var affine = weights.Linear(clock, "norm_out.linear").chunk(2, 1);
        var scaled = weights.Normalize(hidden, "norm_out.norm", true, PackedGeometry.Epsilon)
            .mul_(1 + affine[1].index_select(0, sequence.Times)).add_(affine[0].index_select(0, sequence.Times));
        return new LatentStreams(weights.Linear(scaled.narrow(1, sequence.VideoStart, video.size(1)), "proj_out"),
            weights.Linear(scaled.narrow(1, sequence.Prompt.size(1), sequence.Sound), "audio_proj_out")).Move();
    }

    private Tensor Time(Tensor values)
    {
        if (config.CurveRows == 0)
            return nn.functional.silu(DiffusionBlocks.Embed(weights,
                DiffusionBlocks.TimeFeatures(values, config.Frequency), "time_embedder"));
        // The sampled basis already includes the nonlinearity. Interpolate
        // each clock independently on the closed interval, including t=1.
        var table = weights["adaln_t_table"];
        var positions = values.clamp(0, 1) * (config.CurveRows - 1);
        var floor = positions.floor().clamp_max_(config.CurveRows - 2);
        var indices = floor.to_type(ScalarType.Int64);
        var lower = table.index_select(0, indices);
        return lower + (table.index_select(0, indices + 1) - lower) * (positions - floor).unsqueeze(1);
    }

    internal LatentStreams Sample(Tensor prompt, Tensor initial, Tensor audio, PackedSchedule schedule, int steps)
    {
        using var scope = NewDisposeScope();
        int frames = checked((int)initial.size(2)), height = checked((int)initial.size(3) / 2);
        int width = checked((int)initial.size(4) / 2);
        var video = initial.view(1, config.Channels, frames, height, 2, width, 2).permute(0, 2, 3, 5, 1, 4, 6)
            .reshape(1, -1, 4 * config.Channels).contiguous();
        var state = new LatentStreams(video, audio);
        var layout = Prepare(prompt, frames, height, width, checked((int)audio.size(1)));
        // A schedule defines grid points, including the terminal zero.
        var picture = Sigmas(schedule.VideoShift, steps, schedule.DirectPixels);
        var sound = Sigmas(schedule.AudioShift, steps, schedule.DirectPixels);
        var readout = schedule.DirectPixels ? empty([1, video.size(1), config.Width], dtype: ScalarType.Float32) : null;
        for (int i = 0; i + 1 < picture.Length; ++i)
        {
            using var step = NewDisposeScope();
            ct.ThrowIfCancellationRequested();
            var velocity = Predict(state, layout, 1f - picture[i], 1f - sound[i],
                i + 2 == picture.Length ? readout : null);
            Advance(video, velocity.Video, picture[i], picture[i + 1]);
            Advance(audio, velocity.Audio, sound[i], sound[i + 1]);
        }
        var output = readout is null
            ? video.view(1, frames, height, width, config.Channels, 2, 2).permute(0, 4, 1, 2, 5, 3, 6).reshape(initial.shape)
            : readout.view(1, frames, height, width, config.Width).permute(0, 4, 1, 2, 3).contiguous();
        return new LatentStreams(output.MoveToOuterDisposeScope(), audio);
    }

    private static float[] Sigmas(float shift, int steps, bool direct)
    {
        if (steps < 1 || !(shift > 0) || !float.IsFinite(shift))
            throw new InvalidDataException("Invalid packed sampling grid.");
        Tensor grid;
        if (direct)
        {
            // Published pi-Flow grid presets for the direct readout. Run at
            // the requested resolution throughout, with no external upscaler.
            var (count, maximum, ratio) = steps switch
            {
                2 => (2, 0.93, 0.85),
                4 => (4, 0.96, 0.70),
                _ => (3, 0.96, 0.45)
            };
            double end = maximum * ratio / (count - 1 + ratio);
            grid = cat([linspace(maximum, end, count, dtype: ScalarType.Float32), zeros([1L], dtype: ScalarType.Float32)], 0);
        }
        else grid = linspace(1, 0, Math.Max(steps, 2), dtype: ScalarType.Float32);
        var levels = (shift * grid / (1 + (shift - 1) * grid)).data<float>().ToArray();
        for (int i = 1; i < levels.Length; ++i)
            if (!(levels[i - 1] > levels[i])) throw new InvalidDataException("Invalid packed trajectory.");
        return levels;
    }

    private static void Advance(Tensor state, Tensor velocity, float sigma, float next)
    {
        float ratio = next / sigma;
        var clean = state + (1f - (1f - sigma)) * velocity;
        state.mul_(ratio).add_(clean * (1f - ratio));
    }
}
