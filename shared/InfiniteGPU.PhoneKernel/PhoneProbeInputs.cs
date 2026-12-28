using System.Buffers.Binary;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.MobileProvider;

/// <summary>Independent frames from the declared input contracts only. Never sample user buffers.</summary>
internal static class PhoneProbeInputs
{
    internal static byte[][] Create(Region region, int pass, bool signed, CancellationToken ct)
    {
        var data = new byte[region.InputCount][];
        int positive = region.Steps[0] is { Operation.Kind: OperationKind.MatMul, Inputs: [var a, var b] } && a != b
            ? a : -1;
        for (int slot = 0; slot < data.Length; slot++)
        {
            ct.ThrowIfCancellationRequested();
            var spec = region.Values[slot];
            var bytes = data[slot] = new byte[spec.Bytes];
            int zero = spec.IsAffineQuantized && spec.Type == ScalarType.UInt8 ? 128 : 0;
            for (int channel = 0; channel < spec.ParameterCount; channel++)
            {
                if ((channel & 4095) == 0) ct.ThrowIfCancellationRequested();
                var parameters = new AffineParameters(1d / (8 << (channel % 3)), zero, spec.Type == ScalarType.Int8);
                parameters.Write(bytes.AsSpan(channel * AffineParameters.PrefixBytes));
            }
            Fill(bytes.AsSpan(spec.ParameterBytes), spec.Type, zero, pass, slot, positive, signed,
                region.RequiresInputValidation, ct);
        }
        return data;
    }

    private static void Fill(Span<byte> values, ScalarType type, int zero, int pass, int slot,
        int positive, bool signed, bool boundedIndex, CancellationToken ct)
    {
        // Complex numbers contain two independent FP32 lanes. A Float64 physical port is eight
        // bytes wide but has the same numerical contract as the logical double on the CPU.
        int width = type switch
        {
            ScalarType.Bool or ScalarType.Int8 or ScalarType.UInt8 or ScalarType.Float8E4M3FN => 1,
            ScalarType.Int32 or ScalarType.Float32 or ScalarType.Complex64 => 4,
            ScalarType.Int64 or ScalarType.UInt64 or ScalarType.Float64 => 8,
            _ => throw new InvalidDataException()
        };
        for (int i = 0; !values.IsEmpty; i++, values = values[width..])
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            int numerator = (i * (11 + slot) + slot + pass * 7) % 29 + 1;
            bool negative = signed && (pass == 1 && slot != positive || pass == 2 && ((i + slot) & 1) != 0);
            float value = (negative ? -numerator : numerator) / 32f;
            switch (type)
            {
                case ScalarType.Float32 or ScalarType.Complex64:
                    BinaryPrimitives.WriteSingleLittleEndian(values, value);
                    break;
                case ScalarType.Float64:
                    BinaryPrimitives.WriteDoubleLittleEndian(values, value);
                    break;
                case ScalarType.Bool:
                    values[0] = (byte)((i + pass + slot) & 1);
                    break;
                case ScalarType.Float8E4M3FN:
                    values[0] = (byte)((negative ? 0xb0 : 0x30) | (numerator & 7));
                    break;
                case ScalarType.Int8 or ScalarType.UInt8:
                    bool subtract = negative && (zero > 0 || type == ScalarType.Int8);
                    values[0] = unchecked((byte)(zero + (subtract ? -numerator : numerator)));
                    break;
                // Exercise high and low bits so a lossy float conversion cannot pass by accident.
                // Index ports use a small pattern checked by the runtime before dispatch.
                case ScalarType.Int32:
                    int word = (1 << 25) + numerator;
                    BinaryPrimitives.WriteInt32LittleEndian(values, boundedIndex ? (i + pass + slot) & 1 :
                        negative ? -word : word);
                    break;
                case ScalarType.Int64:
                case ScalarType.UInt64:
                    // Negative signed words exercise the unsigned high bit as well.
                    long wide = (1L << 57) + (1 << 25) + numerator;
                    BinaryPrimitives.WriteInt64LittleEndian(values, boundedIndex ? (i + pass + slot) & 1 :
                        negative ? -wide : wide);
                    break;
            }
        }
    }
}
