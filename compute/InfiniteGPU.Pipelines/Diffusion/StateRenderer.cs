using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class LtxDenoiser
{
    internal LtxRotation StatePositions(int frames, int height, int width, int temporal, int spatial, int fps,
        bool render)
    {
        var video = Grid(frames, height, width, temporal, spatial, fps);
        var state = video.clone();
        var time = ((arange(frames, dtype: ScalarType.Float32) * temporal + 2.5) / fps / 20)
            .view(frames, 1, 1).expand(frames, height, width).reshape(-1, 1);
        state.narrow(1, 0, 1).copy_(time);
        return LtxRotation.Create(render ? cat([video, state], 0) : state, config.Width, config.Heads);
    }

    /// <summary>The generator predicts unit-sphere states. The renderer prepends
    /// noisy video tokens to their fixed, projected state conditions. The third
    /// branch skips self-attention in one block for spatiotemporal guidance.</summary>
    internal Tensor WorldPrediction(Tensor input, Tensor? state, Tensor prompts, LtxRotation rotation, float sigma)
    {
        using var scope = NewDisposeScope();
        string root = state is null ? "world." : "";
        var time = DiffusionBlocks.TimeFeatures(state is null ? tensor(sigma * 1000) :
            tensor(new float[] { sigma * 1000, 0 }), 256);
        var clock = Clock(time, root, "", false);
        var projection = weights.Linear(input, root + "proj_in");
        if (state is not null) projection = cat([projection, weights.Linear(state, "vjepa_patchify_proj")], 1);
        var hidden = projection.repeat([2, 1, 1]);
        var positive = prompts.narrow(0, 0, 1);
        Tensor? perturbed = null;
        int skip = Math.Min(28, config.Layers - 1);
        for (int i = 0; i < config.Layers; ++i)
        {
            ct.ThrowIfCancellationRequested();
            string path = $"{root}transformer_blocks.{i}.";
            if (i == skip) perturbed = hidden.narrow(0, 0, 1).clone();
            using var layer = NewDisposeScope();
            Run(hidden, prompts, false);
            if (perturbed is not null) Run(perturbed, positive, i == skip);

            void Run(Tensor values, Tensor context, bool perturb)
            {
                var gates = Condition(values, context, path, config.Heads, rotation, clock, perturb);
                if (state is null) _ops.Feed(values, path, gates);
                else
                {
                    long count = input.size(1);
                    for (int part = 0; part < 2; ++part)
                        _ops.Feed(values.narrow(1, part * count, count), path,
                            gates.Select(g => g.narrow(1, part, 1)).ToArray());
                }
            }
        }
        var values = cat([hidden, perturbed!], 0).narrow(1, 0, input.size(1));
        var velocity = Output(values, clock, root);
        var branches = (state is null ? velocity : input - velocity * sigma).chunk(3, 0);
        var guided = branches[0] + (state is null ? 2 : 3) * (branches[0] - branches[1]) + (branches[0] - branches[2]);
        return guided.MoveToOuterDisposeScope();
    }
}
