using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Language.Transformer;

/// <summary>
/// Optional accelerator for a dense projection with frozen weights. Implementations borrow their
/// inputs and return a new tensor with the same dtype and device as the input, without bias.
/// Return false to request the default implementation. The caller owns the accelerator's lifetime.
/// </summary>
public interface IFrozenLinearDevice
{
    /// <summary>Compute input × weightᵀ. The result has shape [tokens, weight.rows].</summary>
    bool TryForward(Tensor input, Tensor weight, out Tensor output);

    /// <summary>Compute gradient × weight. The result has shape [tokens, weight.columns].</summary>
    bool TryBackward(Tensor gradient, Tensor weight, out Tensor output);
}

/// <summary>First-order derivatives for a frozen weight. The low-rank adapter remains a normal autograd graph.</summary>
internal static class FrozenLinear
{
    private const int ScratchElements = (1024 * 1024) / sizeof(float);
    // Keep LibTorch on CPUs that run the native AVX-512 path efficiently, even if they have no
    // dedicated BF16 instruction. Respect an explicit AVX2 limit on the native CPU backend.
    private static readonly bool Avx2Only = X86Base.X64.IsSupported && Avx2.IsSupported &&
        (!Avx512F.IsSupported || string.Equals(Environment.GetEnvironmentVariable("ONEDNN_MAX_CPU_ISA")
            ?? Environment.GetEnvironmentVariable("DNNL_MAX_CPU_ISA"), "AVX2", StringComparison.OrdinalIgnoreCase));

    internal static Tensor Project(Tensor input, Tensor weight, Tensor? bias, IFrozenLinearDevice? device,
        AdaptiveMatrix? optimizer = null, ProjectionTiming? timing = null)
    {
        if (device == null && optimizer != null && timing == null)
        {
            if (!is_grad_enabled()) return optimizer.Linear(input, weight, bias);
            if (optimizer.CanTrain(input, weight, bias))
                return input.requires_grad
                    ? InputDerivative.apply(input, new Projection(weight, bias, null, false, optimizer))
                    : optimizer.Forward(input, weight, bias);
        }
        if (timing != null && device == null && input.requires_grad && !weight.requires_grad &&
            bias?.requires_grad != true && input.is_cpu() && input.dtype == ScalarType.Float32)
            return InputDerivative.apply(input, new Projection(weight, bias, null, false, Timing: timing));
        if (device is null && (!Avx2Only || !is_grad_enabled()) ||
            !input.is_cpu() || weight.requires_grad || bias?.requires_grad == true)
            return F.linear(input, weight, bias);
        bool blocked = UseBlockedGradient(weight);
        if ((device != null || blocked) && is_grad_enabled() && input.requires_grad)
            return InputDerivative.apply(input, new Projection(weight, bias, device, blocked));
        return Forward(input, weight, bias, device);
    }

    internal static bool UseBlockedGradient(Tensor weight) =>
        Avx2Only && weight.dtype == ScalarType.BFloat16 && weight.numel() >= 128L * 1024;

    private static Tensor Forward(Tensor input, Tensor weight, Tensor? bias, IFrozenLinearDevice? device)
    {
        if (device == null || !device.TryForward(input, weight, out var output))
            return F.linear(input, weight, bias);
        if (!ValidOutput(output, input, weight.size(0)))
            throw new InvalidOperationException("The linear accelerator returned an invalid projection.");
        return bias is null ? output : output.add_(bias);
    }

    private static bool ValidOutput(Tensor? result, Tensor input, long columns) =>
        result is not null && !result.IsInvalid && result.is_cpu() && result.dtype == input.dtype &&
        result.dim() == 2 && result.size(0) == input.size(0) && result.size(1) == columns;

    private sealed record Projection(Tensor Weight, Tensor? Bias, IFrozenLinearDevice? Device, bool Blocked,
        AdaptiveMatrix? Optimizer = null, ProjectionTiming? Timing = null);

    private sealed class InputDerivative : autograd.SingleTensorFunction<InputDerivative>
    {
        public override string Name => nameof(FrozenLinear);

        public override Tensor forward(autograd.AutogradContext ctx, params object[] vars)
        {
            // The stage owns immutable weight storage until all outstanding frames are released.
            var projection = (Projection)vars[1];
            ctx.save_data(nameof(Projection), projection);
            if (projection.Optimizer is { } optimizer)
                return optimizer.Forward((Tensor)vars[0], projection.Weight, projection.Bias);
            return Forward((Tensor)vars[0], projection.Weight, projection.Bias, projection.Device);
        }

        public override List<Tensor> backward(autograd.AutogradContext ctx, Tensor grad_output)
        {
            var projection = (Projection)ctx.get_data(nameof(Projection));
            var weight = projection.Weight;
            // TorchSharp requires an undefined derivative for the non-tensor options argument.
            if (projection.Optimizer is { } optimizer)
                return [optimizer.InputGradient(grad_output, weight), null!];
            if (projection.Timing is { } timing)
            {
                var start = Stopwatch.GetTimestamp();
                var result = grad_output.mm(weight);
                timing.Observe(start);
                return [result, null!];
            }
            if (projection.Device is { } device && device.TryBackward(grad_output, weight, out var gradient)
                && ValidOutput(gradient, grad_output, weight.size(1)))
                return [gradient, null!];
            return [projection.Blocked ? Gradient(grad_output, weight) : grad_output.mm(weight), null!];
        }
    }

    internal static Tensor Gradient(Tensor gradient, Tensor weight)
    {
        long rows = weight.size(0), width = weight.size(1), tokens = gradient.size(0);
        // Keep a small, independent sum for each of the four reduction lanes used by the
        // native AVX2 BF16 dot product. Identical rounding matters over many decoder layers.
        if (Avx2.IsSupported && gradient.dtype == ScalarType.BFloat16 && weight.is_contiguous() &&
            tokens is >= 1 and <= 5 && rows % 4 == 0 && width % 8 == 0 &&
            weight.numel() <= int.MaxValue / sizeof(ushort) && width * tokens <= 128 * 1024)
            return OrderedGradient(gradient, weight, (int)tokens, (int)rows, (int)width);
        return BlockedGradient(gradient, weight);
    }

    private static Tensor OrderedGradient(Tensor gradient, Tensor weight, int tokens, int rows, int width)
    {
        using var scope = NewDisposeScope();
        var scales = gradient.to_type(ScalarType.Float32).contiguous();
        var accumulators = zeros(4, tokens, width, ScalarType.Float32, CPU);
        var source = MemoryMarshal.Cast<byte, float>(scales.bytes);
        var matrix = MemoryMarshal.Cast<byte, ushort>(weight.bytes);
        var destination = MemoryMarshal.Cast<byte, float>(accumulators.bytes);
        for (int row = 0; row < rows; row++)
        {
            var a = Vector256.Create(source[row]);
            var b = tokens >= 2 ? Vector256.Create(source[rows + row]) : default;
            var c = tokens >= 3 ? Vector256.Create(source[2 * rows + row]) : default;
            var d = tokens >= 4 ? Vector256.Create(source[3 * rows + row]) : default;
            var e = tokens >= 5 ? Vector256.Create(source[4 * rows + row]) : default;
            int lane = (row & 3) * tokens * width;
            for (int j = 0; j < width; j += 8)
            {
                // Expand eight BF16 values by placing their bits in the high word of each FP32 lane.
                var words = Vector128.LoadUnsafe(ref matrix[row * width + j]);
                var weights = Avx2.ShiftLeftLogical(Avx2.ConvertToVector256Int32(words), 16).AsSingle();
                int index = lane + j;
                Accumulate(ref destination[index], weights, a);
                if (tokens >= 2) Accumulate(ref destination[index + width], weights, b);
                if (tokens >= 3) Accumulate(ref destination[index + 2 * width], weights, c);
                if (tokens >= 4) Accumulate(ref destination[index + 3 * width], weights, d);
                if (tokens >= 5) Accumulate(ref destination[index + 4 * width], weights, e);
            }
        }
        return accumulators.sum(0L).to_type(ScalarType.BFloat16).MoveToOuterDisposeScope();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Accumulate(ref float value, Vector256<float> weight, Vector256<float> scale) =>
        (Vector256.LoadUnsafe(ref value) + scale * weight).StoreUnsafe(ref value);

    /// <summary>
    /// For Y = X Wᵀ, dX = dY W. Accumulate in FP32 while streaming contiguous rows of the existing
    /// BF16 tensor. The scratch buffer is recycled within one call and never retained by autograd.
    /// </summary>
    internal static Tensor BlockedGradient(Tensor gradient, Tensor weight)
    {
        using var scope = NewDisposeScope();
        int width = checked((int)weight.size(1));
        int rows = checked((int)weight.size(0));
        int tile = Math.Min(rows, Math.Max(1, ScratchElements / width));
        if (tile >= 16) tile -= tile % 16;
        var source = gradient.to_type(ScalarType.Float32);
        var result = zeros(gradient.size(0), width, ScalarType.Float32, CPU);
        var storage = empty(tile, width, ScalarType.Float32, CPU);
        for (int start = 0; start < rows; start += tile)
        {
            using var block = NewDisposeScope();
            int count = Math.Min(tile, rows - start);
            var slab = count == tile ? storage : storage.narrow(0, 0, count);
            slab.copy_(weight.narrow(0, start, count));
            result.addmm_(source.narrow(1, start, count), slab);
        }
        return result.to_type(ScalarType.BFloat16).MoveToOuterDisposeScope();
    }
}
