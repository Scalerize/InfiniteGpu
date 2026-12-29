using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

/// <summary>A single token against immutable BF16 rows. Widen weights in registers while
/// accumulating either W x or Wᵀ g in FP32. Keep the same read order as the BLAS path.</summary>
internal static class DenseVector
{
    internal static int TileRows(int rows, int width) =>
        Math.Min(rows, PipelinePlanner.ConversionBufferBytes / sizeof(float) / width);

    internal static bool TryProject(IMatrixRows source, Tensor input, Tensor? bias, bool adjoint, CancellationToken ct,
        [NotNullWhen(true)] out Tensor? output)
    {
        output = null;
        if (!Vector.IsHardwareAccelerated || source is not DenseMatrixRows { SupportsBFloat16: true } matrix ||
            matrix.Columns is < 128 or > 4096 || matrix.Rows is < 128 or > 65536 || adjoint && matrix.Rows > 4096 ||
            input.ndim != 2 || input.size(0) != 1 || input.size(1) != (adjoint ? matrix.Rows : matrix.Columns) ||
            !input.is_cpu() || input.dtype != ScalarType.Float32 || !input.is_contiguous() ||
            is_grad_enabled() || get_num_threads() != 1)
            return false;
        int width = matrix.Columns, count = matrix.Rows;
        int resultColumns = adjoint ? width : count;
        if (bias is not null && (bias.ndim != 1 || bias.size(0) != resultColumns ||
            !bias.is_cpu() || bias.dtype != ScalarType.Float32 || bias.requires_grad))
            return false;

        ct.ThrowIfCancellationRequested();
        using var scope = NewDisposeScope();
        int tile = TileRows(count, width);
        var storage = new MatrixTileReader(matrix, ScalarType.BFloat16).Allocate(tile);
        var buffer = MemoryMarshal.Cast<byte, ushort>(storage.bytes);
        var result = empty(1, resultColumns, dtype: ScalarType.Float32, device: CPU);
        var target = MemoryMarshal.Cast<byte, float>(result.bytes);
        var values = MemoryMarshal.Cast<byte, float>(input.bytes);
        if (adjoint) target.Clear();
        for (int first = 0; first < count;)
        {
            int take = Math.Min(tile, count - first);
            var part = buffer[..(take * width)];
            matrix.ReadBFloat16Rows(first, take, part, ct);
            if (adjoint) AddRows(part, width, values.Slice(first, take), target, ct);
            else if (width is 512 or 2048 && (take & 1) == 0 && width % Vector<ushort>.Count == 0)
                DotPairs(part, width, values, target.Slice(first, take), ct);
            else DotRows(part, width, values, target.Slice(first, take), ct);
            first += take;
        }
        if (bias is not null) result.add_(bias);
        output = result.MoveToOuterDisposeScope();
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DotPairs(ReadOnlySpan<ushort> weights, int width, ReadOnlySpan<float> input,
        Span<float> output, CancellationToken ct)
    {
        var x = MemoryMarshal.Cast<float, Vector<float>>(input);
        // Two independent reductions share the input loads and retain the original FP32 order.
        for (int row = 0; row < output.Length; row += 2)
        {
            if ((row & 63) == 0) ct.ThrowIfCancellationRequested();
            var pair = MemoryMarshal.Cast<ushort, Vector<ushort>>(weights.Slice(row * width, 2 * width));
            int half = pair.Length / 2;
            var lo0 = Vector<float>.Zero;
            var hi0 = Vector<float>.Zero;
            var lo1 = Vector<float>.Zero;
            var hi1 = Vector<float>.Zero;
            for (int j = 0; j < half; j++)
            {
                Vector.Widen(pair[j], out var a, out var b);
                Vector.Widen(pair[half + j], out var c, out var d);
                var left = x[2 * j];
                var right = x[2 * j + 1];
                lo0 = Vector.MultiplyAddEstimate(Vector.AsVectorSingle(a << 16), left, lo0);
                hi0 = Vector.MultiplyAddEstimate(Vector.AsVectorSingle(b << 16), right, hi0);
                lo1 = Vector.MultiplyAddEstimate(Vector.AsVectorSingle(c << 16), left, lo1);
                hi1 = Vector.MultiplyAddEstimate(Vector.AsVectorSingle(d << 16), right, hi1);
            }
            output[row] = Vector.Sum(lo0 + hi0);
            output[row + 1] = Vector.Sum(lo1 + hi1);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DotRows(ReadOnlySpan<ushort> weights, int width, ReadOnlySpan<float> input,
        Span<float> output, CancellationToken ct)
    {
        var x = MemoryMarshal.Cast<float, Vector<float>>(input);
        for (int row = 0; row < output.Length; row++)
        {
            if ((row & 63) == 0) ct.ThrowIfCancellationRequested();
            var words = weights.Slice(row * width, width);
            var blocks = MemoryMarshal.Cast<ushort, Vector<ushort>>(words);
            var low = Vector<float>.Zero;
            var high = Vector<float>.Zero;
            for (int j = 0; j < blocks.Length; j++)
            {
                Vector.Widen(blocks[j], out var a, out var b);
                low = Vector.MultiplyAddEstimate(Vector.AsVectorSingle(a << 16), x[2 * j], low);
                high = Vector.MultiplyAddEstimate(Vector.AsVectorSingle(b << 16), x[2 * j + 1], high);
            }
            float sum = Vector.Sum(low + high);
            for (int i = blocks.Length * Vector<ushort>.Count; i < width; i++)
                sum += BitConverter.Int32BitsToSingle(words[i] << 16) * input[i];
            output[row] = sum;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AddRows(ReadOnlySpan<ushort> weights, int width, ReadOnlySpan<float> gradient,
        Span<float> result, CancellationToken ct)
    {
        var dx = MemoryMarshal.Cast<float, Vector<float>>(result);
        for (int row = 0; row < gradient.Length; row++)
        {
            if ((row & 63) == 0) ct.ThrowIfCancellationRequested();
            var words = weights.Slice(row * width, width);
            var blocks = MemoryMarshal.Cast<ushort, Vector<ushort>>(words);
            var factor = new Vector<float>(gradient[row]);
            for (int j = 0; j < blocks.Length; j++)
            {
                Vector.Widen(blocks[j], out var a, out var b);
                dx[2 * j] = Vector.MultiplyAddEstimate(Vector.AsVectorSingle(a << 16), factor, dx[2 * j]);
                dx[2 * j + 1] = Vector.MultiplyAddEstimate(Vector.AsVectorSingle(b << 16), factor, dx[2 * j + 1]);
            }
            for (int i = blocks.Length * Vector<ushort>.Count; i < width; i++)
                result[i] += BitConverter.Int32BitsToSingle(words[i] << 16) * gradient[row];
        }
    }
}
