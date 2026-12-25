using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed partial class WindowEncoder
{
    private Tensor Attend(Tensor windows, Tensor? positions, string path, int level, long side)
    {
        using var scope = NewDisposeScope();
        int heads = grid.Heads[level];
        var names = grid.Projections;
        string relative = path + names.Relative;
        long length = checked(side * side);
        int tile = stage.Limits.PrefillChunkTokens;
        var table = RelativeBias(relative, side, level, heads);
        // Most windows fit in one tile. For larger ones, keep the position table
        // and gather only the query rows currently being evaluated against all keys.
        var bias = grid.Image == null || tile >= length ? table.Slice(0, length) : null;
        bool cosine = grid.Image?.Continuous == true;
        var scale = cosine ? _weights[relative + "logit_scale"].clamp_max(Math.Log(100)).exp()
            .mul_(Math.Sqrt(windows.size(-1) / heads)) : null;
        long count = windows.size(0);
        long step = grid.Image == null ? count : Math.Max(1L, tile / length);
        var result = step >= count ? null : empty_like(windows);
        for (long first = 0; first < count; first += step)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            long size = Math.Min(step, count - first);
            var (q, k, v) = _weights.Triple(windows.narrow(0, first, size), path + names.Query,
                path + names.Key, path + names.Value);
            var cell = positions?.narrow(0, first, size);
            if (scale is not null)
            {
                Tensor Unit(Tensor x) => Neural.Unit(x.view(size, side * side, heads, -1));
                // Compensate for SDPA's automatic inverse square-root scale.
                q = Unit(q).mul_(scale.transpose(0, 1)).reshape(q.shape);
                k = Unit(k).reshape(k.shape);
            }
            var attended = bias is not null
                ? Neural.Attention(q, k, v, heads, Scores(0, length))
                : Neural.AttentionRows(q, k, v, heads, tile, stage.Cancellation, Scores);
            var values = _weights.Linear(attended, path + names.Output);
            if (result is null) return values.MoveToOuterDisposeScope().MoveToOuterDisposeScope();
            result.narrow(0, first, size).copy_(values);

            Tensor Scores(long start, long rows)
            {
                var scores = bias ?? table.Slice(start, rows);
                if (cell is null) return scores;
                var mask = cell.narrow(1, start, rows).ne(cell.transpose(1, 2))
                    .to_type(ScalarType.Float32).mul_(cosine ? -200 : -100);
                return scores + mask.unsqueeze(1);
            }
        }
        return result!.MoveToOuterDisposeScope();
    }

    private Tensor FeedForward(Tensor state, string path, bool post)
    {
        var names = grid.Projections;
        Tensor Branch(Tensor input)
        {
            var x = post ? input : _weights.Norm(input, path + "layernorm_after", epsilon);
            var inner = Neural.Activate(_weights.Linear(x, path + names.Expand), activation);
            var output = _weights.Linear(inner, path + names.Contract);
            return post ? _weights.Norm(output, path + "layernorm_after", epsilon) : output;
        }
        long rows = state.numel() / state.size(-1);
        int step = stage.Limits.PrefillChunkTokens;
        if (grid.Image == null || rows <= step) return Branch(state).add_(state);
        var flat = state.contiguous().view(rows, -1);
        for (long first = 0; first < rows; first += step)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            var tile = flat.narrow(0, first, Math.Min(rows - first, step));
            tile.add_(Branch(tile));
        }
        return flat.view(state.shape);
    }

    private Tensor RelativeTable(string path, long side, int level)
    {
        using var scope = NewDisposeScope();
        var training = grid.Image!.Pretrained![level];
        var axis = arange(1 - side, side, dtype: ScalarType.Float32);
        Tensor Scale(int original)
        {
            double divisor = original > 1 ? original - 1 : Math.Max(1, side - 1);
            return axis.sign() * (axis.abs() * (8.0 / divisor) + 1).log2() / 3.0;
        }
        var vertical = Scale(training.Height).view(-1, 1).expand(-1, axis.size(0));
        var horizontal = Scale(training.Width).expand(axis.size(0), -1);
        var coordinates = stack([vertical, horizontal], -1).reshape(-1, 2);
        var hidden = _weights.Linear(coordinates, path + "continuous_position_bias_mlp.0").relu_();
        return _weights.Linear(hidden, path + "continuous_position_bias_mlp.2").sigmoid_().mul_(16)
            .MoveToOuterDisposeScope();
    }
}
