using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class QuantizationProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        TensorSpec data = new(kind.Type, [side, side]);
        if (kind.Operation == OperationKind.FakeQuantize)
            return new([data], [new(new FakeQuantization(.25f, 3, -8, 7), [0])], [1], 1 << 20);
        if (kind.Operation == OperationKind.FakeQuantizeGradient)
            return new([data, new TensorSpec(ScalarType.Bool, [side, side])],
                [new(new QuantizationGradient(), [0, 1])], [2], 1 << 20);

        bool encode = kind.Operation == OperationKind.QuantizeLinear;
        var storage = encode ? kind.Output == ScalarType.Unknown ? ScalarType.UInt8 : kind.Output : kind.Type;
        var op = new LinearQuantization(encode, !kind.OmitZeroPoint, outputType: encode ? storage : ScalarType.Float32);
        long[] shape = kind.PerChannel ? [side] : [];
        TensorSpec scale = new(ScalarType.Float32, shape);
        if (kind.OmitZeroPoint)
            return new([data, scale], [new(op, [0, 1])], [2], 1 << 20);
        return new([data, scale, new TensorSpec(storage, shape)], [new(op, [0, 1, 2])], [3], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var op = program.Steps[0].Operation;
        var inputs = program.Values.Take(program.InputCount).Select(s => new byte[s.Bytes]).ToArray();
        var output = new byte[program.Values[^1].Bytes];
        var unpacked = MemoryMarshal.Cast<byte, float>(program.Values[0].Type == ScalarType.Float32
            ? inputs[0].AsSpan() : output.AsSpan());
        if (op is not LinearQuantization quantization)
        {
            var result = MemoryMarshal.Cast<byte, float>(output);
            for (int i = 0; i < unpacked.Length; i++)
            {
                float value = unpacked[i] = ((i * 3 + seed) % 65 - 32) / 8f;
                if (op is FakeQuantization fake)
                {
                    int integer = checked((int)MathF.Round(value / fake.Scale)) + fake.ZeroPoint;
                    result[i] = (Math.Clamp(integer, fake.Minimum, fake.Maximum) - fake.ZeroPoint) * fake.Scale;
                }
                else
                {
                    byte mask = inputs[1][i] = (byte)((seed + i) % 2);
                    result[i] = value * mask;
                }
            }
            return (inputs, output);
        }

        bool signed = (quantization.Quantize ? program.Values[^1].Type : program.Values[0].Type) == ScalarType.Int8;
        var scales = MemoryMarshal.Cast<byte, float>(inputs[1]);
        var packed = quantization.Quantize ? output : inputs[0];
        for (int i = 0; i < scales.Length; i++)
        {
            scales[i] = 1f / (4 << ((i + seed) % 3));
            if (quantization.HasZeroPoint) inputs[2][i] = unchecked((byte)((signed ? -4 : 120) + (i % 7)));
        }
        for (int i = 0; i < packed.Length; i++)
        {
            int channel = i % scales.Length;
            int zero = !quantization.HasZeroPoint ? 0 :
                signed ? unchecked((sbyte)inputs[2][channel]) : inputs[2][channel];
            if (quantization.Quantize)
            {
                float value = unpacked[i] = ((i * 47 + seed) % 769 - 384) * .125f;
                int integer = checked((int)MathF.Round(value / scales[channel])) + zero;
                packed[i] = unchecked((byte)(signed ? Math.Clamp(integer, -128, 127) : Math.Clamp(integer, 0, 255)));
            }
            else
            {
                int value = ((i * 59 + seed) & 255) - (signed ? 128 : 0);
                packed[i] = unchecked((byte)value);
                unpacked[i] = (value - zero) * scales[channel];
            }
        }
        return (inputs, output);
    }
}
