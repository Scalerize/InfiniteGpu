using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>DaViT alternates local spatial attention and global attention between channels.
/// Keep feature maps in NHWC order so token tiles can be normalized and updated in place.</summary>
internal sealed class DualAttentionEncoder(StageContext stage, DualAttentionGeometry model)
{
    private const double Epsilon = 1e-5;
    private readonly ModelWeights _weights = stage.Weights;
    private readonly int _tile = stage.Limits.PrefillChunkTokens;

    internal Tensor Transform(Tensor input)
    {
        using var scope = NewDisposeScope();
        var state = input.alias();
        for (int i = stage.Start; i < Math.Min(stage.End, model.Projection); ++i)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            var layer = model.Layers[i];
            if (layer.Reduction)
            {
                var next = Reduce(state, layer);
                state.Dispose();
                state = next;
                continue;
            }
            Convolve(state, layer, 1);
            if (layer.Channel) Channel(state, layer);
            else Spatial(state, layer);
            Convolve(state, layer, 2);
            FeedForward(state, layer);
        }
        return state.MoveToOuterDisposeScope();
    }

    private Tensor Reduce(Tensor state, DualAttentionLayer layer)
    {
        using var scope = NewDisposeScope();
        string norm = layer.Prefix + "norm";
        var input = layer.PreNorm ? _weights.Norm(state, norm, Epsilon) : state;
        var reduced = Convolution(input, layer.Projection, layer.Stride, layer.Padding, 1);
        return (layer.PreNorm ? reduced.contiguous() : _weights.Norm(reduced, norm, Epsilon)).MoveToOuterDisposeScope();
    }

    private Tensor Convolution(Tensor input, string path, int stride, int padding, int groups) =>
        nn.functional.conv2d(input.permute(0, 3, 1, 2), _weights[path + ".weight"], _weights.Optional(path + ".bias"),
            [stride, stride], [padding, padding], groups: groups).permute(0, 2, 3, 1);

    private void Convolve(Tensor state, DualAttentionLayer layer, int index)
    {
        using var scope = NewDisposeScope();
        state.add_(Convolution(state, layer.Convolution(index), 1, layer.Padding, layer.Channels));
    }

    private void Spatial(Tensor state, DualAttentionLayer layer)
    {
        long height = state.size(1), width = state.size(2), channels = layer.Channels;
        long side = model.Window, rows = side * side;
        long step = side * Math.Max(1L, _tile / rows);
        for (long top = 0; top < height; top += side)
        for (long left = 0; left < width; left += step)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            long h = Math.Min(side, height - top), w = Math.Min(step, width - left);
            long count = (w + side - 1) / side;
            var region = state.narrow(1, top, h).narrow(2, left, w);
            var input = _weights.Norm(region, layer.AttentionNorm, Epsilon);
            // The trained model pads after normalization and does not mask the padded keys.
            if (h < side || w < count * side)
                input = nn.functional.pad(input, new long[] { 0, 0, 0, count * side - w, 0, side - h });
            var windows = input.view(side, count, side, channels).transpose(0, 1).reshape(count, rows, channels);
            var qkv = _weights.Linear(windows, layer.AttentionPath + "qkv").chunk(3, -1);
            var attended = Attend(qkv[0], qkv[1], qkv[2], layer.Groups);
            var result = _weights.Linear(attended, layer.AttentionPath + "proj")
                .view(count, side, side, channels).transpose(0, 1).reshape(1, side, count * side, channels);
            region.add_(result.narrow(1, 0, h).narrow(2, 0, w));
        }
    }

    private Tensor Attend(Tensor query, Tensor key, Tensor value, int groups)
    {
        long length = query.size(1);
        if (length <= _tile) return Neural.Attention(query, key, value, groups);
        var output = empty_like(query);
        for (long row = 0; row < length; row += _tile)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            long n = Math.Min(_tile, length - row);
            output.narrow(1, row, n).copy_(Neural.Attention(query.narrow(1, row, n), key, value, groups));
        }
        return output;
    }

    private void Channel(Tensor state, DualAttentionLayer layer)
    {
        using var scope = NewDisposeScope();
        int width = layer.Channels, groups = layer.Groups, depth = width / groups;
        var tokens = state.view(-1, width);
        long rows = tokens.size(0);
        string packed = layer.AttentionPath + "qkv";
        Tensor Group(Tensor input) => input.view(-1, groups, depth).transpose(0, 1);
        // Accumulate Q^T K for the entire image before changing any residual. Separate projections
        // read each row of packed QKV once even when V cannot be retained alongside Q and K.
        var scores = zeros([groups, depth, depth], ScalarType.Float32);
        Tensor? retained = null;
        for (long first = 0; first < rows; first += _tile)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            var x = _weights.Norm(tokens.narrow(0, first, Math.Min(_tile, rows - first)), layer.AttentionNorm, Epsilon);
            var parts = rows <= _tile ? _weights.Linear(x, packed).chunk(3, -1) :
                _weights.ProjectRows(x, packed, 0, 2 * width).chunk(2, -1);
            var q = Group(parts[0]).mul_(1 / Math.Sqrt(rows));
            scores.add_(q.transpose(1, 2).bmm(Group(parts[1])));
            if (rows <= _tile) retained = parts[2].MoveToOuterDisposeScope();
        }
        var weights = scores.softmax(-1).transpose(1, 2);
        for (long first = 0; first < rows; first += _tile)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            var residual = tokens.narrow(0, first, Math.Min(_tile, rows - first));
            var v = retained ?? _weights.ProjectRows(_weights.Norm(residual, layer.AttentionNorm, Epsilon), packed, 2 * width, width);
            var output = Group(v).bmm(weights).transpose(0, 1).reshape(-1, width);
            residual.add_(_weights.Linear(output, layer.AttentionPath + "proj"));
        }
    }

    private void FeedForward(Tensor state, DualAttentionLayer layer)
    {
        using var scope = NewDisposeScope();
        var tokens = state.view(-1, layer.Channels);
        long rows = tokens.size(0);
        for (long first = 0; first < rows; first += _tile)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            var residual = tokens.narrow(0, first, Math.Min(_tile, rows - first));
            var normalized = _weights.Norm(residual, layer.FeedForwardNorm, Epsilon);
            var hidden = Neural.Activate(_weights.Linear(normalized, layer.FeedForward + "fc1"), model.Activation);
            residual.add_(_weights.Linear(hidden, layer.FeedForward + "fc2"));
        }
    }
}
