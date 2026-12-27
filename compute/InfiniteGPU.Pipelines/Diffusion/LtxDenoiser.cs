using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal readonly record struct LtxGrid(LtxRotation Video, LtxRotation Audio, LtxRotation VideoTime);
internal readonly record struct LtxClock(Tensor Output, Tensor Self, Tensor? Prompt, Tensor? Exchange, Tensor? Gate);

/// <summary>One coupled residual update. The two directions of audiovisual
/// attention read the same normalized snapshot before either residual changes.</summary>
internal sealed partial class LtxDenoiser(ModelWeights weights, LtxGeometry config, int tile, CancellationToken ct)
{
    private readonly LtxAttention _ops = new(weights, tile, ct);

    private static Tensor Times(int length, int scale, int rate)
    {
        var edges = (arange(length + 1, dtype: ScalarType.Float32) * scale + (1 - scale)).clamp_min(0) / rate;
        return (edges.narrow(0, 0, length) + edges.narrow(0, 1, length)) / 40;
    }

    private static Tensor Grid(int frames, int height, int width, int temporal, int spatial, int fps)
    {
        var t = Times(frames, temporal, fps).view(frames, 1, 1).expand(frames, height, width);
        Tensor Spatial(int length) => (arange(length, dtype: ScalarType.Float32) + 0.5) * spatial / 2048;
        var y = Spatial(height).view(1, height, 1).expand(frames, height, width);
        var x = Spatial(width).view(1, 1, width).expand(frames, height, width);
        return stack([t, y, x], -1).reshape(-1, 3);
    }

    internal LtxGrid Prepare(int frames, int height, int width, int temporal, int spatial, int fps, int samples)
    {
        var grid = Grid(frames, height, width, temporal, spatial, fps);
        var video = LtxRotation.Create(grid, config.Width, config.Heads);
        var time = LtxRotation.Create(grid.narrow(1, 0, 1), config.AudioWidth, config.AudioHeads);
        var audio = LtxRotation.Create(Times(samples, 4, 100).unsqueeze(1), config.AudioWidth, config.AudioHeads);
        return new(video, audio, time);
    }

    private LtxClock Clock(Tensor time, string root, string stream, bool exchange)
    {
        var value = Embedding(time, root + stream + "time_embed");
        var self = Project(value, root + stream + "time_embed");
        var prompt = config.PromptTiming ? Projected(time.narrow(0, 0, 1), root + stream + "prompt_adaln") : null;
        if (!exchange) return new(value.narrow(0, 0, 1), self, prompt, null, null);
        string cross = root + "av_cross_attn_" + (stream.Length == 0 ? "video_" : "audio_");
        var modulation = Projected(time, cross + "scale_shift");
        var gate = Projected(time, cross + (stream.Length == 0 ? "a2v_gate" : "v2a_gate"));
        return new(value, self, prompt, modulation, gate);

        Tensor Embedding(Tensor t, string path) => DiffusionBlocks.Embed(weights, t, path + ".emb.timestep_embedder");
        Tensor Project(Tensor x, string path) => weights.Linear(nn.functional.silu(x), path + ".linear");
        Tensor Projected(Tensor t, string path) => Project(Embedding(t, path), path);
    }

    private static Tensor[] Parameters(Tensor table, Tensor? time)
    {
        var learned = table.view(1, 1, table.size(0), -1);
        return (time is null ? learned : learned + time.view(1, time.size(0), table.size(0), -1)).unbind(2);
    }

    // The clean state and noisy video each have one timestep. Broadcast the two
    // parameter rows over the grid instead of repeating nine full-width tables.
    private static Tensor Modulate(Tensor x, Tensor shift, Tensor scale) =>
        shift.size(1) == 1 ? x * (1 + scale) + shift :
        (x.view(x.size(0), 2, -1, x.size(-1)) * (1 + scale.unsqueeze(2)) + shift.unsqueeze(2)).reshape(x.shape);

    private static Tensor Gate(Tensor update, Tensor value) => value.size(1) == 1 ? update.mul_(value) :
        update.view(update.size(0), 2, -1, update.size(-1)).mul_(value.unsqueeze(2)).view(update.shape);

    private Tensor[] Condition(Tensor values, Tensor context, string path, int heads, LtxRotation rotation,
        LtxClock clock, bool perturb = false)
    {
        var gates = Parameters(weights[path + "scale_shift_table"], clock.Self);
        var prompt = Parameters(weights[path + "prompt_scale_shift_table"], clock.Prompt);
        using var scope = NewDisposeScope();
        var input = Modulate(LtxAttention.Rms(values), gates[0], gates[1]);
        var self = _ops.Attend(input, input, path + "attn1.", heads, rotation, perturb: perturb);
        values.add_(Gate(self, gates[2]));
        var query = Modulate(LtxAttention.Rms(values), gates[6], gates[7]);
        var source = Modulate(context, prompt[0], prompt[1]);
        values.add_(Gate(_ops.Attend(query, source, path + "attn2.", heads), gates[8]));
        return gates;
    }

    private void Exchange(LatentStreams states, string path, LtxGrid positions, LtxClock video, LtxClock audio)
    {
        using var scope = NewDisposeScope();
        (Tensor[] Params, Tensor Gate) Cross(string medium, LtxClock clock)
        {
            var table = weights[path + medium + "_a2v_cross_attn_scale_shift_table"];
            return (Parameters(table.narrow(0, 0, 4), clock.Exchange!),
                Parameters(table.narrow(0, 4, 1), clock.Gate!)[0]);
        }
        var (v, vg) = Cross("video", video);
        var (a, ag) = Cross("audio", audio);
        var picture = LtxAttention.Rms(states.Video);
        var sound = LtxAttention.Rms(states.Audio);
        states.Video.add_(_ops.Attend(Modulate(picture, v[1], v[0]), Modulate(sound, a[1], a[0]),
            path + "audio_to_video_attn.", config.AudioHeads, positions.VideoTime, positions.Audio).mul_(vg));
        states.Audio.add_(_ops.Attend(Modulate(sound, a[3], a[2]), Modulate(picture, v[3], v[2]),
            path + "video_to_audio_attn.", config.AudioHeads, positions.Audio, positions.VideoTime).mul_(ag));
    }

    private Tensor Output(Tensor hidden, LtxClock clock, string root)
    {
        long width = hidden.size(-1);
        var affine = (weights[root + "scale_shift_table"].view(1, 1, 2, width) +
            clock.Output.view(1, -1, 1, width)).unbind(2);
        var y = nn.functional.layer_norm(hidden, [width], eps: 1e-6);
        return weights.Linear(Modulate(y, affine[0], affine[1]), root + "proj_out");
    }

    internal LatentStreams Predict(LatentStreams samples, Tensor[] prompts, LtxGrid grid, float timestep)
    {
        using var scope = NewDisposeScope();
        var time = DiffusionBlocks.TimeFeatures(tensor(timestep), 256);
        var video = Clock(time, "", "", true);
        var audio = Clock(time, "", "audio_", true);
        var states = new LatentStreams(weights.Linear(samples.Video, "proj_in").repeat([2, 1, 1]),
            weights.Linear(samples.Audio, "audio_proj_in").repeat([2, 1, 1]));
        for (int i = 0; i < config.Layers; ++i)
        {
            ct.ThrowIfCancellationRequested();
            using var layer = NewDisposeScope();
            string path = $"transformer_blocks.{i}.";
            var visual = Condition(states.Video, prompts[0], path, config.Heads, grid.Video, video);
            var language = Condition(states.Audio, prompts[1], path + "audio_", config.AudioHeads, grid.Audio, audio);
            Exchange(states, path, grid, video, audio);
            _ops.Feed(states.Video, path, visual);
            _ops.Feed(states.Audio, path + "audio_", language);
        }
        return new LatentStreams(Output(states.Video, video, ""), Output(states.Audio, audio, "audio_")).Move();
    }
}
