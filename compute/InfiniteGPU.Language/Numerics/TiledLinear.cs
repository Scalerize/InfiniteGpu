using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

/// <summary>Apply row-addressable weights without a full matrix or a private mapping of the entire shard.</summary>
internal static class TiledLinear
{
    internal static Tensor Project(IMatrixRows source, Tensor input, Tensor? bias, CancellationToken cancellation) =>
        Project(source, input, bias, cancellation, 0, source.Rows);

    /// <summary>Compute a contiguous range of output channels from a packed projection.
    /// Only the selected weight rows are read, including for nonresident matrices.</summary>
    internal static Tensor Project(IMatrixRows source, Tensor input, Tensor? bias, CancellationToken cancellation,
        int firstRow, int rowCount, bool wide = false)
    {
        if (firstRow < 0 || rowCount < 1 || firstRow > source.Rows - rowCount ||
            input.dim() < 1 || input.size(-1) != source.Columns ||
            bias is not null && (bias.dim() != 1 || bias.size(0) != source.Rows))
            throw new InvalidDataException("Streamed matrix shape mismatch.");
        cancellation.ThrowIfCancellationRequested();
        using var phase = PhasedWeights.Open(source, cancellation);
        source = phase.Rows;
        using var scope = NewDisposeScope();
        int rows = Math.Min(rowCount, Math.Max(1, PipelinePlanner.ConversionBufferBytes / sizeof(float) / source.Columns));
        var shape = input.shape;
        shape[^1] = rowCount;
        var output = empty(shape, dtype: wide ? ScalarType.Float32 : input.dtype, device: input.device);
        input = Activations(source, input);
        if (wide) input = input.to_type(ScalarType.Float32);
        long length = input.numel();
        if (!wide && rowCount == source.Rows && !source.Transposed && source is IMatrixVector vector &&
            length > 0 && length <= (long)vector.MaxBatch * source.Columns && input.is_cpu() &&
            length <= int.MaxValue / sizeof(float) && output.numel() <= int.MaxValue / sizeof(float) &&
            input.dtype == ScalarType.Float32 && input.is_contiguous() && !is_grad_enabled() &&
            vector.TryMultiply(MemoryMarshal.Cast<byte, float>(input.bytes),
                MemoryMarshal.Cast<byte, float>(output.bytes), cancellation))
        {
            if (bias is not null) output.add_(bias);
            return output.MoveToOuterDisposeScope();
        }
        var reader = new MatrixTileReader(source, input.dtype);
        var staging = reader.Allocate(rows);
        bool transfer = !input.is_cpu() || input.dtype != reader.DType;
        // A strided view lets BLAS write into the final activation. Keep the streamed dense
        // path to one weight tile even when the input contains a long sequence of image patches.
        var features = source is DenseMatrixRows or GgufMatrixRows && input.is_cpu() && input.dtype == ScalarType.Float32 &&
            !is_grad_enabled() ? input.reshape(-1, source.Columns) : null;
        var destination = features is null ? null : output.view(-1, rowCount);
        for (int first = 0; first < rowCount;)
        {
            cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int take = Math.Min(rowCount - first, rows);
            var matrix = staging.narrow(0, 0, take);
            reader.Read(firstRow + first, take, matrix, cancellation);
            if (wide) FrozenMatrix.RoundBFloat16(matrix.bytes);
            if (transfer) matrix = matrix.to(input.dtype, input.device);
            // The same storage is overwritten on every tile. Caches for immutable transforms cannot retain it.
            var intercept = bias?.narrow(0, firstRow + first, take);
            if (features is not null && destination is not null)
            {
                var part = destination.narrow(1, first, take);
                if (intercept is not null) part.copy_(intercept);
                part.addmm_(features, matrix.t(), beta: intercept is null ? 0 : 1, alpha: 1);
            }
            else
            {
                var result = nn.functional.linear(input, matrix, intercept);
                output.narrow(-1, first, take).copy_(result);
            }
            first += take;
        }
        return output.MoveToOuterDisposeScope();
    }

    internal static Tensor Lookup(IMatrixRows source, ReadOnlySpan<int> tokens, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var phase = PhasedWeights.Open(source, cancellation);
        source = phase.Rows;
        using var scope = NewDisposeScope();
        var result = empty(tokens.Length, source.Columns, dtype: ScalarType.Float32, device: CPU);
        var data = MemoryMarshal.Cast<byte, float>(result.bytes);
        if (source is IIndexedMatrixRows indexed)
        {
            indexed.Gather(tokens, data, cancellation);
            return result.MoveToOuterDisposeScope();
        }
        for (int i = 0; i < tokens.Length; i++)
        {
            int offset = checked(i * source.Columns);
            var row = data.Slice(offset, source.Columns);
            // A run of media placeholders can span hundreds of identical token IDs.
            if (i > 0 && tokens[i - 1] == tokens[i]) data.Slice(offset - source.Columns, source.Columns).CopyTo(row);
            else source.ReadRows(tokens[i], 1, row, cancellation);
        }
        return result.MoveToOuterDisposeScope();
    }

    // ModelOpt W4A4 uses a calibrated FP32 scalar and an E4M3 scale per sixteen activations.
    // Reproduce nearest-even E2M1 rounding in FP32 for the CPU kernel. W4A16 bypasses this step.
    internal static Tensor Activations(IMatrixRows source, Tensor input) =>
        source.Activation is { } calibration ? ByteActivations.Apply(input, calibration) :
        source.ActivationScale is { } scale ? QuantizeInput(input, scale) : input;

    private static Tensor QuantizeInput(Tensor input, float global)
    {
        using var scope = NewDisposeScope();
        var copy = input.to(ScalarType.Float32, CPU, copy: true).contiguous();
        var data = MemoryMarshal.Cast<byte, float>(copy.bytes);
        while (!data.IsEmpty)
        {
            var group = data[..16];
            float maximum = 0;
            foreach (float x in group) maximum = Math.Max(maximum, Math.Abs(x));
            float scale = RoundScale(maximum / (6 * global)) * global;
            foreach (ref float x in group)
            {
                float magnitude = Math.Min(6, Math.Abs(x) / scale);
                float rounded = magnitude <= 2 ? MathF.Round(magnitude * 2) * 0.5f :
                    magnitude <= 4 ? MathF.Round(magnitude) : MathF.Round(magnitude * 0.5f) * 2;
                x = MathF.CopySign(rounded * scale, x);
            }
            data = data[16..];
        }
        return copy.to(input.dtype, input.device).MoveToOuterDisposeScope();
    }

    private static float RoundScale(float value) => Math.Max(1f / 512, ByteActivations.E4M3(value));
}
