using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Geometry;

/// <summary>Build the latent, image, and time rows directly in the single residual stream.</summary>
internal sealed class FlowEmbedding(StageContext stage, FlowConfiguration config, string prefix)
{
    private readonly ModelWeights _weights = stage.Weights;

    internal Tensor Project(Tensor condition, Tensor noise, int tokens)
    {
        using var scope = NewDisposeScope();
        int count = config.NumLatent / config.PatchSize;
        var state = empty(1, tokens, config.HiddenSize);
        var patches = config.PatchSize == 1 ? noise : noise.view(1, config.PatchSize, count, config.DimLatent)
            .transpose(1, 2).reshape(1, count, -1);
        _weights.CopyRows(prefix + "pos_mtx", 0, state.narrow(1, 0, count).squeeze(0));
        var step = stage.Limits.PrefillChunkTokens;
        for (int i = 0; i < count;)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int rows = Math.Min(step, count - i);
            var latent = _weights.Linear(patches.narrow(1, i, rows), prefix + "z_proj");
            state.narrow(1, i, rows).add_(latent);
            i += rows;
        }

        string projection = prefix + "cond_embedder.y_proj.";
        for (int i = 0; i < config.ConditionTokens;)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int rows = Math.Min(step, config.ConditionTokens - i);
            var features = _weights.Linear(condition.narrow(1, i, rows), projection + "fc1");
            var embedded = _weights.Linear(Neural.Activate(features, "gelu_new"), projection + "fc2");
            state.narrow(1, count + i, rows).copy_(embedded);
            i += rows;
        }

        int time = count + config.ConditionTokens;
        int offset = 0;
        AddTime("time_start", config.TimeEpsilon, config.TimeStartTokens);
        AddTime("time_end", 1, config.TimeEndTokens);
        AddTime("time_delta", 1 - config.TimeEpsilon, config.TimeDeltaTokens);
        return state.MoveToOuterDisposeScope();

        void AddTime(string name, double value, int rows)
        {
            if (rows == 0) return;
            using var embedding = NewDisposeScope();
            var root = prefix + "time_embedder_dict." + name + ".";
            var phase = _weights[root + "freqs"] * value;
            var sinusoid = cat([phase.cos(), phase.sin()], -1).unsqueeze(0);
            var hidden = nn.functional.silu(_weights.Linear(sinusoid, root + "mlp.0"));
            var item = _weights.Linear(hidden, root + "mlp.2");
            var target = state.narrow(1, time + offset, rows);
            _weights.CopyRows(prefix + "cond_pos_mtx", offset, target.squeeze(0));
            target.add_(item);
            offset += rows;
        }
    }
}
