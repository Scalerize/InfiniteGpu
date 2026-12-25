using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

/// <summary>Each group reads only its own output channels. Every query attends
/// to all keys. The final projection still operates on the original channel order.</summary>
internal static class ProjectedHeads
{
    internal static Tensor Apply(ModelWeights weights, Tensor input, string query, string key, string value,
        int heads, HeadGroupPlan plan, CancellationToken ct, Action<Tensor, int>? rotate = null)
    {
        if (input.shape is not [1, var length, var width] || heads < 1 || width % heads != 0 ||
            plan.Count < 1 || plan.Count > heads || plan.QueryRows < 1)
            throw new InvalidDataException("Invalid grouped attention input.");
        using var scope = NewDisposeScope();
        int tokens = checked((int)length);
        int stride = checked((int)(width / heads));
        var result = CpuStorage.Parameter(input.shape, input.dtype, input.device);
        for (int first = 0; first < heads;)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            int count = Math.Min(plan.Count, heads - first);
            int offset = checked(first * stride), columns = checked(count * stride);
            // Release each projection and its views before computing the next
            // matrix. Only the contiguous head-major representation survives.
            Tensor HeadMajor(string projection, bool keys)
            {
                using var scope = NewDisposeScope();
                var part = weights.ProjectRows(input, projection, offset, columns);
                if (keys) rotate?.Invoke(part, count);
                var views = HeadMajorAttention.Split(part, count);
                if (views.is_contiguous()) return views.MoveToOuterDisposeScope();
                var contiguous = CpuStorage.Parameter(views.shape, views.dtype, views.device);
                contiguous.copy_(views);
                return contiguous.MoveToOuterDisposeScope();
            }
            var keys = HeadMajor(key, true);
            var values = HeadMajor(value, false);
            var q = weights.ProjectRows(input, query, offset, columns);
            rotate?.Invoke(q, count);
            // Spend the same score budget on longer query tiles. Keep the original
            // layout for short inputs and incomplete batches of CPU threads.
            int parallel = HeadMajorAttention.BatchHeads(count, tokens, plan.QueryRows);
            int group = parallel > 0 && count % parallel == 0 && (long)plan.QueryRows * count <= (long)tokens * parallel
                ? parallel : count;
            HeadMajorAttention.Apply(q, keys, values, tokens, plan.QueryRows, group, ct);
            result.narrow(2, offset, columns).copy_(q);
            first += count;
        }
        return result.MoveToOuterDisposeScope();
    }

    // Both destinations are safe. The residual is distinct from the context,
    // or each row replaces its own context after all channels were consumed.
    internal static Tensor Project(ModelWeights weights, Tensor context, string output, int tile,
        CancellationToken ct, Tensor? residual = null)
    {
        var batches = new ProjectionBatches(checked((int)context.size(1)), tile);
        for (int i = 0; i < batches.Count; i++)
        {
            using var batch = NewDisposeScope();
            ct.ThrowIfCancellationRequested();
            var (start, count) = batches[i];
            var input = context.narrow(1, start, count);
            var projected = weights.Linear(input, output);
            if (residual is null) input.copy_(projected);
            else residual.narrow(1, start, count).add_(projected);
        }
        return residual ?? context;
    }
}
