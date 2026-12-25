using System.Numerics;
using System.Runtime.InteropServices;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

/// <summary>FP32 delta-rule decode. Each lane owns an independent value channel. The state
/// is updated in its existing storage without constructing a rank-one tensor at every token.</summary>
internal static class DeltaVector
{
    internal static bool Supports(Tensor queries, Tensor state) =>
        Vector.IsHardwareAccelerated && !is_grad_enabled() && queries.is_cpu() && state.is_cpu() &&
        queries.dtype == ScalarType.Float32 && state.dtype == ScalarType.Float32 &&
        queries.size(2) % Vector<float>.Count == 0 && state.is_contiguous() &&
        queries.numel() <= int.MaxValue / sizeof(float) && state.numel() <= int.MaxValue / sizeof(float);

    internal static Tensor Update(Tensor q, Tensor k, Tensor v, Tensor decay, Tensor beta, Tensor state,
        int threads, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        int count = checked((int)q.size(0));
        int heads = checked((int)q.size(1));
        int width = checked((int)q.size(2));
        var result = empty(count, heads, width, dtype: ScalarType.Float32, device: CPU);
        q = q.contiguous();
        k = k.contiguous();
        v = v.contiguous();
        decay = decay.contiguous();
        beta = beta.contiguous();
        // Channel groups never share state. Keep every head's tokens in causal order
        // on one thread. Use a single loop for small decodes to avoid scheduler overhead.
        long work = (long)count * heads * width * width;
        int parts = (int)Math.Min(Math.Min(heads, threads), work / (256 * 1024));
        if (parts <= 1) UpdateHeads(0, heads);
        else
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = parts, CancellationToken = ct };
            int Start(int i) => (int)((long)i * heads / parts);
            Parallel.For(0, parts, options, i => UpdateHeads(Start(i), Start(i + 1)));
        }
        return result.MoveToOuterDisposeScope();

        void UpdateHeads(int begin, int end) => Run(q, k, v, decay, beta, state, result, begin, end, ct);
    }

    private static void Run(Tensor q, Tensor k, Tensor v, Tensor decay, Tensor beta, Tensor state, Tensor result,
        int begin, int end, CancellationToken ct)
    {
        int count = checked((int)q.size(0));
        int heads = checked((int)q.size(1));
        int width = checked((int)q.size(2));
        int columns = width / Vector<float>.Count;
        int stride = width * columns;
        var query = MemoryMarshal.Cast<byte, float>(q.bytes);
        var key = MemoryMarshal.Cast<byte, float>(k.bytes);
        var values = MemoryMarshal.Cast<byte, Vector<float>>(v.bytes);
        var rates = MemoryMarshal.Cast<byte, float>(decay.bytes);
        var gates = MemoryMarshal.Cast<byte, float>(beta.bytes);
        var matrix = MemoryMarshal.Cast<byte, Vector<float>>(state.bytes);
        var output = MemoryMarshal.Cast<byte, Vector<float>>(result.bytes);
        // A head's state often fits in cache, while a full layer of states does not.
        for (int head = begin; head < end; ++head)
        {
            for (int row = 0; row < count; ++row)
            {
                ct.ThrowIfCancellationRequested();
                int slot = row * heads + head;
                int first = slot * width;
                var retention = new Vector<float>(rates[slot]);
                var gate = new Vector<float>(gates[slot]);
                int j = 0;
                // Two adjacent vectors share one state cache line on AVX2. Keep the two
                // accumulators independent and store only the updated state.
                for (; j + 1 < columns; j += 2)
                {
                    int offset = head * stride + j;
                    var leftSum = Vector<float>.Zero;
                    var rightSum = Vector<float>.Zero;
                    for (int i = 0, index = offset; i < width; ++i, index += columns)
                    {
                        var coefficient = new Vector<float>(key[first + i]);
                        leftSum += matrix[index] * retention * coefficient;
                        rightSum += matrix[index + 1] * retention * coefficient;
                    }
                    int at = slot * columns + j;
                    var left = (values[at] - leftSum) * gate;
                    var right = (values[at + 1] - rightSum) * gate;
                    leftSum = rightSum = Vector<float>.Zero;
                    for (int i = 0, index = offset; i < width; ++i, index += columns)
                    {
                        var coefficient = new Vector<float>(key[first + i]);
                        var weight = new Vector<float>(query[first + i]);
                        var x = matrix[index] * retention + left * coefficient;
                        var y = matrix[index + 1] * retention + right * coefficient;
                        matrix[index] = x;
                        matrix[index + 1] = y;
                        leftSum += x * weight;
                        rightSum += y * weight;
                    }
                    output[at] = leftSum;
                    output[at + 1] = rightSum;
                }
                for (; j < columns; ++j)
                {
                    int offset = head * stride + j;
                    var estimate = Vector<float>.Zero;
                    for (int i = 0, index = offset; i < width; ++i, index += columns)
                    {
                        var prior = matrix[index] * retention;
                        matrix[index] = prior;
                        estimate += prior * key[first + i];
                    }
                    var update = (values[slot * columns + j] - estimate) * gate;
                    var sum = Vector<float>.Zero;
                    for (int i = 0, index = offset; i < width; ++i, index += columns)
                    {
                        var next = matrix[index] + update * key[first + i];
                        matrix[index] = next;
                        sum += next * query[first + i];
                    }
                    output[slot * columns + j] = sum;
                }
            }
        }
    }
}
