using System.Buffers.Binary;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.AffineFunction;
using static InfiniteGPU.Runtime.AffineParameters;

namespace InfiniteGPU.Runtime;

internal static partial class QuantizedKernel
{
    // One contiguous block of parameters is part of the tensor allocation. Read the
    // selected channel in place rather than expanding scales to the full input shape.
    private static void Channels(QuantizedTensorOperation op, int axis, TensorSpec[] inputs,
        ReadOnlyMemory<byte>[] data, TensorSpec output, Span<byte> result, CancellationToken token)
    {
        bool encoding = op.ChannelAxis.HasValue;
        var encoded = encoding ? output : inputs[0];
        int channels = encoded.ParameterCount;
        int prefix = encoded.ParameterBytes;
        int count = encoded.Bytes - prefix;
        int stride = 1;
        foreach (long dim in encoded.Dimensions.AsSpan()[(axis + 1)..]) stride = checked(stride * (int)dim);
        var source = data[0].Span;
        var payload = source[inputs[0].ParameterBytes..];
        var destination = result[output.ParameterBytes..];
        for (int channel = 0; channel < channels; ++channel)
        {
            if ((channel & 4095) == 0) token.ThrowIfCancellationRequested();
            int offset = channel * PrefixBytes;
            AffineParameters config;
            if (encoding)
            {
                double scale = inputs[1].Type == ScalarType.Float64
                    ? BinaryPrimitives.ReadDoubleLittleEndian(data[1].Span[(channel * sizeof(double))..])
                    : BinaryPrimitives.ReadSingleLittleEndian(data[1].Span[(channel * sizeof(float))..]);
                long zero = BinaryPrimitives.ReadInt64LittleEndian(data[2].Span[(channel * sizeof(long))..]);
                config = new(scale, zero, op.Signed);
                config.Write(result[offset..]);
            }
            else config = AffineParameters.Read(source[offset..], op.Signed);

            if (op.Function == ChannelScales)
                BinaryPrimitives.WriteDoubleLittleEndian(result[(channel * sizeof(double))..], config.Scale);
            else if (op.Function == ChannelZeroPoints)
                BinaryPrimitives.WriteInt64LittleEndian(result[(channel * sizeof(long))..], config.ZeroPoint);
            else if (op.Function is ChannelQuantize or Dequantize)
            {
                int block = channels * stride;
                for (int start = 0; start < count; start += block)
                {
                    int first = start + channel * stride;
                    if (encoding)
                        Encode(config, MemoryMarshal.Cast<byte, float>(payload).Slice(first, stride),
                            destination.Slice(first, stride), token);
                    else if ((double)(float)config.Scale == config.Scale)
                        Decode(config, payload.Slice(first, stride),
                            MemoryMarshal.Cast<byte, float>(destination).Slice(first, stride), token);
                    else
                    {
                        // ATen multiplies by a double per-channel scale before rounding to FP32.
                        var values = MemoryMarshal.Cast<byte, float>(destination).Slice(first, stride);
                        var raw = payload.Slice(first, stride);
                        for (int i = 0; i < stride; ++i)
                        {
                            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                            values[i] = (float)((config.Raw(raw[i]) - config.ZeroPoint) * config.Scale);
                        }
                    }
                }
            }
        }
        if (op.Function is Storage or ChannelFromStorage) payload.CopyTo(destination);
    }
}
