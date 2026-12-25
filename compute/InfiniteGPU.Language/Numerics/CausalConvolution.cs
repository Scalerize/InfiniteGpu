using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.InteropServices;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

/// <summary>Inference over contiguous channel vectors. A recurrent decoder can keep a separate
/// prefix. Other callers can supply an already-padded sequence. No im2col buffer is required.</summary>
internal static class CausalConvolution
{
    internal static Tensor Activate(Tensor input, Tensor kernel, Tensor? bias, Tensor? history, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        int width = checked((int)kernel.size(0)), taps = checked((int)kernel.size(1));
        long count = input.size(0);
        if (history is null)
        {
            var filtered = nn.functional.conv1d(input.t().unsqueeze(0), kernel.unsqueeze(1), bias,
                padding: taps - 1, groups: width).squeeze(0).narrow(1, 0, count).t().contiguous();
            return nn.functional.silu(filtered).MoveToOuterDisposeScope();
        }
        if (TryForward(input, kernel, bias, history, ct, out var direct))
            return direct.silu_().MoveToOuterDisposeScope();
        var all = taps == 1 ? input : cat([history, input], 0);
        if (taps > 1) history.copy_(all.narrow(0, count, taps - 1));
        var result = count == 1 ? (all * kernel.t()).sum(0, keepdim: true)
            : nn.functional.conv1d(all.t().unsqueeze(0), kernel.unsqueeze(1), bias, groups: width).squeeze(0).t();
        if (count == 1 && bias is not null) result.add_(bias);
        return nn.functional.silu(result).MoveToOuterDisposeScope();
    }

    internal static bool TryForward(Tensor input, Tensor kernel, Tensor? bias, Tensor? history, CancellationToken ct,
        [NotNullWhen(true)] out Tensor? result, int dilation = 1)
    {
        result = null;
        if (!Vector.IsHardwareAccelerated || is_grad_enabled() || !Supports(input) || !Supports(kernel) ||
            history is not null && (!Supports(history) || !history.is_contiguous()) ||
            bias is not null && !Supports(bias)) return false;
        int taps = checked((int)kernel.size(1));
        int width = checked((int)kernel.size(0));
        if (dilation < 1 || taps <= 0 || width % Vector<float>.Count != 0 || input.size(1) != width) return false;
        int context = checked((taps - 1) * dilation);
        if (history is not null && (history.size(0) != context || history.size(1) != width)) return false;
        int count = checked((int)input.size(0)) - (history is null ? context : 0);
        if (count < 1) return false;

        using var scope = NewDisposeScope();
        var output = empty(count, width, dtype: ScalarType.Float32, device: CPU);
        var samples = Vectors(input.contiguous());
        var filter = Vectors(kernel.t().contiguous());
        var past = history is not null && taps > 1 ? Vectors(history) : Span<Vector<float>>.Empty;
        var entries = Vectors(output);
        int columns = width / Vector<float>.Count;
        for (int i = 0; i < count; ++i)
        {
            ct.ThrowIfCancellationRequested();
            var row = entries.Slice(i * columns, columns);
            for (int tap = 0; tap < taps; ++tap)
            {
                int offset = (i + tap * dilation) * columns;
                var values = offset < past.Length ? past.Slice(offset, columns) : samples.Slice(offset - past.Length, columns);
                var weights = filter.Slice(tap * columns, columns);
                if (tap == 0)
                    for (int j = 0; j < columns; ++j) row[j] = values[j] * weights[j];
                else
                    for (int j = 0; j < columns; ++j) row[j] = Vector.MultiplyAddEstimate(values[j], weights[j], row[j]);
            }
        }
        if (!past.IsEmpty)
        {
            int take = Math.Min(past.Length, samples.Length);
            past[take..].CopyTo(past);
            samples[^take..].CopyTo(past[^take..]);
        }
        if (bias is not null) output.add_(bias);
        result = output.MoveToOuterDisposeScope();
        return true;
    }

    private static bool Supports(Tensor value) =>
        value.is_cpu() && value.dtype == ScalarType.Float32 && value.numel() <= int.MaxValue / sizeof(float);

    private static Span<Vector<float>> Vectors(Tensor value) => MemoryMarshal.Cast<byte, Vector<float>>(value.bytes);
}
