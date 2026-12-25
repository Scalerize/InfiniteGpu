using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>A stage executes one operation at a time. Reuse its largest page and score buffers
/// across layers, prompt lengths and independent sequences. On CPU use exact-size storage.</summary>
internal sealed class AttentionWorkspace(TransformerShape shape, Workload job) : IDisposable
{
    private Tensor? _page;
    private Tensor? _scores;
    private Tensor? _mask;
    private Tensor? _converted;

    private static Tensor Allocate(int heads, int rows, int width, ScalarType type) =>
        CpuStorage.Empty([checked((long)heads * rows * width)], type).DetachFromDisposeScope();

    internal Tensor Page(ScalarType dtype)
    {
        _page ??= Allocate(2, job.AttentionPageTokens, shape.KeyValueWidth, dtype);
        return _page.view(job.AttentionPageTokens, 2, shape.KeyValueHeads, shape.HeadWidth);
    }

    internal Tensor Convert(Tensor page)
    {
        if (page.dtype == ScalarType.Float32) return page;
        _converted ??= Allocate(2, job.AttentionPageTokens, shape.KeyValueWidth, ScalarType.Float32);
        return _converted.narrow(0, 0, page.numel()).view(page.shape).copy_(page);
    }

    internal Tensor Scores(Tensor queries, Tensor keys, int rows, int columns)
    {
        // For small score blocks the batched call is faster than a separate native call per KV head.
        long elements = checked((long)shape.Heads * rows * columns);
        if (!queries.is_cpu() || rows == 1)
            return queries.bmm(keys.transpose(1, 2)).view(shape.Heads, rows, columns);

        _scores ??= Allocate(shape.Heads, job.ChunkTokens, job.AttentionPageTokens, ScalarType.Float32);
        var scores = _scores.narrow(0, 0, elements).view(shape.KeyValueHeads, -1, columns);
        for (int i = 0; i < shape.KeyValueHeads; i++)
            scores.select(0, i).addmm_(queries.select(0, i), keys.select(0, i).t(), beta: 0, alpha: 1);
        return scores.view(shape.Heads, rows, columns);
    }

    internal Tensor Mask(Device device, int rows, int columns)
    {
        if (device.type != DeviceType.CPU)
            return full(new long[] { rows, columns }, float.NegativeInfinity, dtype: ScalarType.Float32, device: device);
        _mask ??= Allocate(1, job.ChunkTokens, job.AttentionPageTokens, ScalarType.Float32);
        return _mask.narrow(0, 0, (long)rows * columns).view(rows, columns).fill_(float.NegativeInfinity);
    }

    // Evaluation and autograd have disjoint peaks. Drop every retained view before
    // the next gradient graph, even if a decode was cancelled halfway through a page.
    internal void Clear()
    {
        _page?.Dispose();
        _converted?.Dispose();
        _scores?.Dispose();
        _mask?.Dispose();
        _page = _converted = _scores = _mask = null;
    }

    public void Dispose() => Clear();
}
