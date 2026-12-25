using System.Runtime.InteropServices;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Separated sine and cosine bands. Evaluate only the requested rows, without
/// reserving a table proportional to the maximum supported context.</summary>
internal static class SinusoidalPositions
{
    internal static Tensor Add(Tensor input, int offset)
    {
        using var scope = NewDisposeScope();
        int width = checked((int)input.size(-1));
        int rows = checked((int)input.size(-2));
        if (offset < 0 || rows < 1 || offset > int.MaxValue - rows || width < 1)
            throw new InvalidDataException("Invalid positional range.");
        bool direct = input.is_cpu() && input.dtype == ScalarType.Float32 && input.is_contiguous() &&
            input.numel() == (long)rows * width;
        var positions = direct ? input.clone() : zeros(rows, width, ScalarType.Float32, CPU);
        var values = MemoryMarshal.Cast<byte, float>(positions.bytes);
        int half = (width + 1) / 2;
        for (int band = 0; band < half; ++band)
        {
            double divisor = Math.Pow(10000, 2.0 * band / width);
            for (int row = 0; row < rows; ++row)
            {
                var (sin, cos) = Math.SinCos((offset + row) / divisor);
                int start = row * width + band;
                values[start] += (float)sin;
                if (band < width / 2) values[start + half] += (float)cos;
            }
        }
        var result = direct ? positions : input + positions.to(input.dtype, input.device);
        return result.MoveToOuterDisposeScope();
    }
}
