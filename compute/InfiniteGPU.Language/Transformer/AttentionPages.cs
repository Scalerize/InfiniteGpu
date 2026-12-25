using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Exact attention over bounded key/value pages. The running maximum, denominator
/// and weighted sum live in FP32, even with BF16 history. Each old page is read once per chunk.</summary>
internal sealed class AttentionPages(AttentionHistory history, AttentionWorkspace workspace, AttentionHistory.Region region,
    int window, int pageRows, int context)
{
    internal Tensor Attend(Tensor queries, Tensor keys, Tensor values, TransformerShape shape, int position, int count,
        CancellationToken ct, Func<int, int, Tensor>? bias = null, KeySelection? selection = null,
        AttentionPages? prefix = null) =>
        AttendCore(queries, keys, values, shape, position, count, ct, bias, selection, prefix);

    // The full encoder memory is visible to every decoder query. It is not appended
    // to the target history and is never masked by the current target offset.
    internal Tensor Source(Tensor queries, TransformerShape shape, int count, int rows, CancellationToken ct) =>
        AttendCore(queries, null, null, shape, rows, count, ct);

    internal void Store(Tensor keys, Tensor values, int position, int count, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var page = workspace.Page(keys.dtype);
        for (int i = Math.Max(0, count - region.Capacity); i < count;)
        {
            ct.ThrowIfCancellationRequested();
            using var block = NewDisposeScope();
            int n = Math.Min(pageRows, count - i);
            var next = page.narrow(0, 0, n);
            next.select(1, 0).copy_(keys.narrow(1, i, n).transpose(0, 1));
            next.select(1, 1).copy_(values.narrow(1, i, n).transpose(0, 1));
            history.Transfer(region, position + i, next, write: true);
            i += n;
        }
    }

    private Tensor AttendCore(Tensor queries, Tensor? keys, Tensor? values, TransformerShape shape, int position,
        int count, CancellationToken ct, Func<int, int, Tensor>? bias = null, KeySelection? selection = null,
        AttentionPages? prefix = null)
    {
        using var scope = NewDisposeScope();
        int kv = shape.KeyValueHeads, heads = shape.Heads, width = shape.HeadWidth;
        long rows = (long)(heads / kv) * count;
        var device = queries.device;
        var dtype = queries.dtype;
        int first = window == 0 ? 0 : Math.Max(0, position - (window - 1));
        if (prefix == null && window == 1 && values is not null)
            return values.unsqueeze(1).expand(-1, heads / kv, -1, -1).reshape(heads, count, width).transpose(0, 1)
                .reshape(count, shape.QueryWidth).MoveToOuterDisposeScope();

        var page = workspace.Page(dtype);
        var q = queries.reshape(kv, rows, width).to_type(ScalarType.Float32);
        var peak = full(new long[] { heads, count, 1 }, float.MinValue, dtype: ScalarType.Float32, device: device);
        var total = zeros_like(peak);
        var output = zeros(heads, count, width, ScalarType.Float32, device);
        double scale = 1 / Math.Sqrt(width);
        // A later pass attends to selected global rows and its own causal
        // window with one running softmax, including overlapping positions twice.
        if (prefix != null) Read(prefix, 0, position + count, 0, selection);
        Read(this, first, position, window, prefix == null ? selection : null);
        void Read(AttentionPages source, int start, int end, int span, KeySelection? selected)
        {
            for (int i = start; i < end;)
            {
                ct.ThrowIfCancellationRequested();
                using var block = NewDisposeScope();
                int n = Math.Min(pageRows, end - i);
                if (selected == null || selected.Intersects(i, n))
                {
                    var prior = page.narrow(0, 0, n);
                    source.Load(i, prior);
                    var loaded = queries.is_cpu() ? workspace.Convert(prior) : prior.to(ScalarType.Float32, device);
                    Accumulate(loaded.select(1, 0).transpose(0, 1), loaded.select(1, 1).transpose(0, 1), i, n, span, selected);
                }
                i += n;
            }
        }
        // Consume current projections without reading them back. Evict old ring entries only
        // after every query in this chunk has seen its own complete prefix.
        for (int i = 0; keys is not null && i < count;)
        {
            ct.ThrowIfCancellationRequested();
            using var block = NewDisposeScope();
            int n = Math.Min(pageRows, count - i);
            Accumulate(keys.narrow(1, i, n).to_type(ScalarType.Float32),
                values!.narrow(1, i, n).to_type(ScalarType.Float32), position + i, n, window, prefix == null ? selection : null);
            i += n;
        }
        if (keys is not null && (count < context - position || shape.Latent?.Loop != null && window == 0))
            Store(keys, values!, position, count, ct);
        return output.div_(total).transpose(0, 1).reshape(count, shape.QueryWidth).to_type(dtype)
            .MoveToOuterDisposeScope();

        void Accumulate(Tensor key, Tensor value, int offset, int n, int span, KeySelection? selected)
        {
            var product = workspace.Scores(q, key, count, n);
            var scores = shape.Residuals?.AttentionCap is { } cap
                ? ScoreCap.Apply(product, (scale, cap)) : product.mul_(scale);
            if (bias != null) scores.add_(bias(offset, n));
            long diagonal = (long)position - offset;
            if (selected != null) scores.add_(selected.Mask(offset, n, device));
            else if (diagonal + 1 < n || span > 0 && diagonal + count > span)
            {
                var mask = workspace.Mask(device, count, n).triu_(diagonal + 1);
                if (span > 0 && diagonal + count > span)
                    mask.add_(full_like(mask, float.NegativeInfinity).tril_(diagonal - span));
                scores.add_(mask);
            }
            // An early page may be entirely outside a sliding query's receptive field.
            // A finite initial maximum yields exp(-infinity) = 0 for each such entry.
            var nextPeak = maximum(peak, scores.amax([2], keepdim: true));
            var correction = peak.sub_(nextPeak).exp_();
            var weights = scores.sub_(nextPeak).exp_();
            total.mul_(correction).add_(weights.sum(2, keepdim: true));
            output.mul_(correction).add_(weights.view(kv, rows, n).bmm(value).view(heads, count, width));
            peak.copy_(nextPeak);
        }
    }

    private void Load(int offset, Tensor page) => history.Transfer(region, offset, page, write: false);
}
