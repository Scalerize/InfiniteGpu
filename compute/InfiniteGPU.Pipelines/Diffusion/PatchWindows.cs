using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Sol-H3 windows. A shifted local window can touch two native
/// clips and attends the global rows of both. Global queries always use
/// their own unshifted clip. Padded rows never enter softmax.</summary>
internal sealed class PatchWindows
{
    private const int Side = 16, Span = PatchDecoder.PerClip;
    private readonly List<(long[] Queries, long[] Keys)> _windows = [];
    internal PartialRotation Rotation { get; }

    internal PatchWindows(int frames, int height, int width, int registers, int pairs, double theta, bool shifted)
    {
        int area = checked(height * width), tokens = checked(frames * area);
        int blocks = checked((frames + Span - 1) / Span);
        int shift = shifted ? Side / 2 : 0, temporal = shifted ? Span / 2 : 0;
        var positions = new float[checked(3 * (tokens + blocks * registers))];
        int Global(int block) => tokens + block * registers;
        static float Local(int i, int length) => 2 * ((i % length + 0.5f) / length) - 1;

        for (int i = 0; i < blocks; ++i)
        {
            int start = i * Span * area;
            int count = Math.Min(tokens - start, Span * area);
            var queries = Range(Global(i), registers);
            _windows.Add((queries, [.. Range(start, count), .. queries]));
        }
        for (int t = -temporal; t < frames; t += Span)
        for (int y = -shift; y < height; y += Side)
        for (int x = -shift; x < width; x += Side)
        {
            int first = Math.Max(0, t), end = Math.Min(frames, t + Span);
            var rows = new List<long>();
            for (int i = first; i < end; ++i)
            for (int j = Math.Max(0, y); j < Math.Min(height, y + Side); ++j)
            for (int k = Math.Max(0, x); k < Math.Min(width, x + Side); ++k)
            {
                int row = i * area + j * width + k;
                rows.Add(row);
                positions[3 * row] = Local(i + temporal, Span);
                positions[3 * row + 1] = Local(j + shift, Side);
                positions[3 * row + 2] = Local(k + shift, Side);
            }
            int a = first / Span, b = (end - 1) / Span;
            _windows.Add((rows.ToArray(), [.. rows, .. Range(Global(a), (b + 1 - a) * registers)]));
        }
        Rotation = PartialRotation.Create(tensor(positions).view(-1, 3) * (2 * Math.PI), pairs, theta);
        static long[] Range(int start, int count) => Enumerable.Range(start, count).Select(i => (long)i).ToArray();
    }

    internal Tensor Attend(Tensor q, Tensor k, Tensor v, int heads, int tile, CancellationToken ct)
    {
        var result = empty_like(q);
        int batch = Math.Min(tile, checked(2 * (int)q.size(-1) / heads));
        foreach (var (queries, keys) in _windows)
        {
            ct.ThrowIfCancellationRequested();
            using var window = NewDisposeScope();
            var qi = tensor(queries);
            var ki = tensor(keys);
            var attention = Neural.AttentionRows(q.index_select(1, qi), k.index_select(1, ki), v.index_select(1, ki),
                heads, batch, ct);
            result.index_copy_(1, qi, attention);
        }
        return result;
    }
}
