using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class ObserverKernel
{
    internal static TensorSpec Shape(MovingQuantization op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length) || inputs[0].Type != ScalarType.Float32 ||
            inputs[0].Dimensions.Length <= op.Axis || inputs[0].Dimensions.Length > 8 ||
            op.PerRow && inputs[0].Dimensions.Length < 2) throw Invalid();
        long count = op.PerRow ? inputs[0].Dimensions[0] : 1;
        for (int i = 1; i < inputs.Length; ++i)
        {
            var arg = inputs[i];
            if (arg.IsAffineQuantized || arg.Dimensions is not [var length] || length != (i < 3 ? 1 : count) ||
                !(i switch
                {
                    1 or 2 => arg.Type is ScalarType.UInt8 or ScalarType.Int32 or ScalarType.Int64 or ScalarType.Bool,
                    6 => arg.Type == ScalarType.Int32,
                    _ => arg.Type == ScalarType.Float32
                })) throw Invalid();
        }
        return op.Projection switch
        {
            0 => inputs[0],
            1 => new(ScalarType.Bool, inputs[0].Dimensions.AsSpan()),
            _ => inputs[op.Projection + 1]
        };
    }

    internal static void Run(MovingQuantization op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data, TensorSpec output,
        Span<byte> result, CancellationToken token)
    {
        if (!Shape(op, inputs).Matches(output)) throw Invalid();
        bool observe = Enabled(data[1].Span);
        bool simulate = Enabled(data[2].Span);
        var values = MemoryMarshal.Cast<byte, float>(data[0].Span);
        var minima = MemoryMarshal.Cast<byte, float>(data[3].Span);
        var maxima = MemoryMarshal.Cast<byte, float>(data[4].Span);
        var scales = MemoryMarshal.Cast<byte, float>(data[5].Span);
        var zeros = MemoryMarshal.Cast<byte, int>(data[6].Span);
        int width = values.Length / minima.Length;
        for (int c = 0; c < minima.Length; ++c)
        {
            token.ThrowIfCancellationRequested();
            var row = values.Slice(c * width, width);
            float low = minima[c], high = maxima[c], scale = scales[c];
            int zero = zeros[c];
            if (observe)
            {
                var (min, max) = AffineParameters.Extrema(row, token);
                low = float.IsInfinity(low) ? min : low + op.AveragingConstant * (min - low);
                high = float.IsInfinity(high) ? max : high + op.AveragingConstant * (max - high);
            }
            if (simulate)
            {
                var parameters = AffineParameters.Range(low, high, op.Minimum, op.Maximum, op.Symmetric);
                scale = (float)parameters.Scale;
                zero = parameters.Zero;
            }
            if (!float.IsFinite(low) || !float.IsFinite(high) || low > high || !float.IsNormal(scale) ||
                scale <= 0 || !float.IsNormal(1f / scale) || zero < op.Minimum || zero > op.Maximum)
                throw Invalid();
            if (op.Projection == 5) MemoryMarshal.Cast<byte, int>(result)[c] = zero;
            else if (op.Projection >= 2)
                MemoryMarshal.Cast<byte, float>(result)[c] = op.Projection switch { 2 => low, 3 => high, _ => scale };
            else if (!simulate)
            {
                if (op.Projection == 0) row.CopyTo(MemoryMarshal.Cast<byte, float>(result)[(c * width)..]);
                else result.Slice(c * width, width).Fill(1);
            }
            else if (op.Projection == 0)
                AffineLanes.Apply(row, default, MemoryMarshal.Cast<byte, float>(result).Slice(c * width, width),
                    scale, zero, op.Minimum, op.Maximum, token);
            else
            {
                float inverse = 1f / scale;
                for (int i = 0; i < width; ++i)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    if (!float.IsFinite(row[i])) throw Invalid();
                    float q = MathF.Round(row[i] * inverse) + zero;
                    result[c * width + i] = q >= op.Minimum && q <= op.Maximum ? (byte)1 : (byte)0;
                }
            }
        }
    }

    private static bool Enabled(ReadOnlySpan<byte> data)
    {
        long value = data.Length switch
        {
            1 => data[0],
            4 => BitConverter.ToInt32(data),
            8 => BitConverter.ToInt64(data),
            _ => throw Invalid()
        };
        return value switch { 0 => false, 1 => true, _ => throw Invalid() };
    }

    private static InvalidDataException Invalid() => new("Invalid quantization observer state.");
}
