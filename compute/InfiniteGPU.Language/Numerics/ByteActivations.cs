using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

/// <summary>Apply a declared activation format to a private, contiguous copy.
/// CopyBackward preserves the derivative with respect to the original input.</summary>
internal static class ByteActivations
{
    internal static Tensor Apply(Tensor input, ActivationQuantization calibration)
    {
        using var scope = NewDisposeScope();
        int columns = checked((int)input.size(-1));
        var copy = empty(input.shape, dtype: ScalarType.Float32, device: CPU).copy_(input);
        Quantize(MemoryMarshal.Cast<byte, float>(copy.bytes), columns, calibration);
        return copy.to(input.dtype, input.device).MoveToOuterDisposeScope();
    }

    internal static void Quantize(Span<float> values, int columns, ActivationQuantization calibration)
    {
        int width = calibration.GroupSize == 0 ? columns : calibration.GroupSize;
        if (width <= 0 || columns <= 0 || values.Length % columns != 0 || !Enum.IsDefined(calibration.Precision))
            throw new InvalidDataException("Invalid input quantization geometry.");
        bool integer = calibration.Precision == ActivationPrecision.Int8;
        while (!values.IsEmpty)
        {
            var row = values[..columns];
            values = values[columns..];
            while (!row.IsEmpty)
            {
                var group = row[..Math.Min(width, row.Length)];
                row = row[group.Length..];
                float scale = calibration.Scale ?? Dynamic(group, integer);
                if (scale <= 0 || !float.IsFinite(scale)) throw new InvalidDataException("Invalid activation scale.");
                foreach (ref var x in group)
                {
                    if (!float.IsFinite(x)) throw new ArithmeticException("Invalid activation.");
                    float code = integer ? Math.Clamp(MathF.Round(x / scale), -128, 127) : E4M3(x / scale);
                    x = code * scale;
                    if (!float.IsFinite(x)) throw new ArithmeticException("Activation overflow.");
                }
            }
        }
    }

    private static float Dynamic(ReadOnlySpan<float> group, bool integer)
    {
        float maximum = 0;
        foreach (float x in group) maximum = Math.Max(maximum, Math.Abs(x));
        // Compressed-tensors uses half the symmetric code range, including -128.
        float scale = maximum / (integer ? 127.5f : 448f);
        return scale == 0 ? 1f : scale;
    }

    internal static float E4M3(float value)
    {
        float x = Math.Abs(value);
        if (x >= 448) x = 448;
        else if (x < 1f / 64) x = MathF.Round(x * 512) / 512;
        else
        {
            // Retain three fraction bits. Exactly halfway, the retained LSB
            // determines whether to carry to the next representable number.
            uint bits = BitConverter.SingleToUInt32Bits(x);
            x = BitConverter.UInt32BitsToSingle((bits + 0x7FFFFu + ((bits >> 20) & 1)) & 0xFFF00000u);
        }
        return MathF.CopySign(x, value);
    }
}
