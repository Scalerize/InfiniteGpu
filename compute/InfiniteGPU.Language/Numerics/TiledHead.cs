using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

/// <summary>Exact vocabulary-wide softmax for a frozen linear head. A checkpoint row is
/// decoded once for both the score and the derivative. No full logits or weight matrix is kept.</summary>
internal static class TiledHead
{
    internal static bool Supports(IMatrixRows rows, Tensor features) =>
        features.is_cpu() && features.dtype == ScalarType.Float32 && features.ndim == 2 &&
        !rows.Transposed && features.size(1) == rows.Columns;

    internal static (double Loss, Tensor Gradient) LossAndGradient(IMatrixRows source, Tensor input,
        ReadOnlySpan<int> targets, double weight, CancellationToken ct, (double Multiplier, double Cap)? softcap = null)
    {
        ct.ThrowIfCancellationRequested();
        using var scope = NewDisposeScope();
        using var frozen = no_grad();
        int count = targets.Length, width = source.Columns;
        if (count < 1 || input.size(0) != count || !Supports(source, input) ||
            targets.ContainsAnyExceptInRange(0, source.Rows - 1))
            throw new InvalidDataException("Mismatched streamed vocabulary or labels.");
        using var phase = PhasedWeights.Open(source, ct);
        source = phase.Rows;
        int tile = VocabularyTiles.Columns(source.Rows, width, count);
        using var window = PackedRowWindow.Open(source, 0, source.Rows, tile);
        var reader = new MatrixTileReader(window ?? source, ScalarType.Float32);
        var storage = reader.Allocate(tile);
        var scores = empty(count, tile, dtype: ScalarType.Float32, device: CPU);
        var derivative = softcap.HasValue ? empty_like(scores) : null;
        // The straight-through derivative of a rounded activation is one. As in
        // FrozenMatrix, rounding is applied only to the input of the forward projection.
        var activations = TiledLinear.Activations(source, input);
        var maximums = full([count, 1], float.NegativeInfinity, dtype: ScalarType.Float32, device: CPU);
        var sums = zeros_like(maximums);
        var targetScores = empty_like(sums);
        var numerator = zeros(count, width, dtype: ScalarType.Float32, device: CPU);
        var targetWeights = empty_like(numerator);
        for (int first = 0; first < source.Rows;)
        {
            ct.ThrowIfCancellationRequested();
            using var local = NewDisposeScope();
            int take = Math.Min(tile, source.Rows - first);
            var matrix = storage.narrow(0, 0, take);
            reader.Read(first, take, matrix, ct);
            var logits = scores.narrow(1, 0, take);
            logits.addmm_(activations, matrix.t(), beta: 0, alpha: 1);
            var slope = derivative?.narrow(1, 0, take);
            if (softcap is { } scale)
            {
                logits.mul_(scale.Multiplier / scale.Cap).tanh_();
                slope!.fill_(1).addcmul_(logits, logits, -1).mul_(scale.Multiplier);
                logits.mul_(scale.Cap);
            }
            Gather(first, take, tile, width, targets, scores, matrix, derivative, targetScores, targetWeights);

            // Rebase the previous sum and weighted rows whenever a larger logit arrives.
            var peak = maximum(maximums, logits.amax([1], keepdim: true));
            var factor = maximums.sub_(peak).exp_();
            sums.mul_(factor);
            numerator.mul_(factor);
            logits.sub_(peak).exp_();
            sums.add_(logits.sum(1, keepdim: true));
            if (slope is not null) logits.mul_(slope);
            numerator.addmm_(logits, matrix);
            maximums.copy_(peak);
            first += take;
        }
        var loss = (maximums.sub_(targetScores) + sums.log()).mean().item<float>();
        if (!float.IsFinite(loss)) throw new ArithmeticException("Invalid cross entropy.");
        // dL/dx = sum_j (p_j - [j == target]) f'(z_j) w_j, with f' = 1 for a linear head.
        var gradient = numerator.div_(sums).sub_(targetWeights).mul_(weight / count);
        return (loss, gradient.MoveToOuterDisposeScope());
    }

    private static void Gather(int first, int take, int stride, int width, ReadOnlySpan<int> targets,
        Tensor scores, Tensor matrix, Tensor? derivative, Tensor targetScores, Tensor targetWeights)
    {
        var logits = MemoryMarshal.Cast<byte, float>(scores.bytes);
        var weights = MemoryMarshal.Cast<byte, float>(matrix.bytes);
        var picked = MemoryMarshal.Cast<byte, float>(targetScores.bytes);
        var rows = MemoryMarshal.Cast<byte, float>(targetWeights.bytes);
        var slopes = derivative is null ? Span<float>.Empty : MemoryMarshal.Cast<byte, float>(derivative.bytes);
        for (int i = 0; i < targets.Length; i++)
        {
            int index = targets[i] - first;
            if ((uint)index >= (uint)take) continue;
            picked[i] = logits[i * stride + index];
            var source = weights.Slice(index * width, width);
            var target = rows.Slice(i * width, width);
            if (slopes.IsEmpty) source.CopyTo(target);
            else
            {
                float slope = slopes[i * stride + index];
                for (int j = 0; j < width; ++j) target[j] = slope * source[j];
            }
        }
    }
}
