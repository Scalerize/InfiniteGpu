using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.AffineFunction;
using static InfiniteGPU.Runtime.AffineParameters;

namespace InfiniteGPU.Runtime;

internal static partial class QuantizedKernel
{
    internal static TensorSpec Shape(QuantizedTensorOperation op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length)) throw Invalid();
        var x = inputs[0];
        var storage = op.Signed ? ScalarType.Int8 : ScalarType.UInt8;
        var dims = x.Dimensions.AsSpan();
        if (op.ChannelAxis is int axis)
        {
            if (x.IsAffineQuantized || x.Type != (op.Function == ChannelFromStorage ? storage : ScalarType.Float32) ||
                axis >= dims.Length || inputs[1].Type is not (ScalarType.Float64 or ScalarType.Float32) ||
                inputs[2].Type != ScalarType.Int64 || inputs[1].Dimensions is not [var scales] ||
                inputs[2].Dimensions is not [var zeros] || scales != dims[axis] || zeros != scales) throw Invalid();
            return new(storage, dims, affineQuantized: true, channelAxis: axis);
        }
        if (op.Function is WeightQuantize or RowOffsets && (dims is not [_, var width] ||
            width > int.MaxValue / 255 || x.ChannelAxis != null || x.VariableAxis != null)) throw Invalid();
        if (op.Function is AffineFunction.Quantize or QuantizeWithInputs or FromStorage or AffineFunction.Dynamic or WeightQuantize)
        {
            if (x.IsAffineQuantized || x.Type != (op.Function == FromStorage ? storage : ScalarType.Float32))
                throw Invalid();
            if (op.ParameterIndex.HasValue)
            {
                if (inputs[1].Type is not (ScalarType.Float32 or ScalarType.Float64) ||
                    inputs[1].Dimensions is not [var count] || count != op.ParameterCount ||
                    inputs[2].Type != ScalarType.Int64 || inputs[2].Dimensions is not [var points] || points != count)
                    throw Invalid();
            }
            else if (op.Function == QuantizeWithInputs &&
                (inputs[1].Type != ScalarType.Float32 || inputs[1].Bytes != sizeof(float) ||
                 inputs[2].Type is not (ScalarType.Int32 or ScalarType.Int64) ||
                 inputs[2].Bytes != (inputs[2].Type == ScalarType.Int64 ? sizeof(long) : sizeof(int))))
                throw Invalid();
            return new(storage, dims, affineQuantized: true);
        }
        if (!x.IsAffineQuantized || x.Type != storage) throw Invalid();
        if (op.Function == RowOffsets) return new(ScalarType.Int32, [dims[0]]);
        if (op.Function == Storage) return new(storage, dims);
        if (op.Function == Dequantize) return new(ScalarType.Float32, dims);
        if (x.ChannelAxis is int channel)
            return op.Function switch
            {
                ChannelScales => new(ScalarType.Float64, [dims[channel]]),
                ChannelZeroPoints => new(ScalarType.Int64, [dims[channel]]),
                _ => throw Invalid()
            };
        if (op.Function == BatchNorm)
        {
            if (dims.Length is not (4 or 5)) throw Invalid();
            for (int i = 1; i < inputs.Length; ++i)
                if (inputs[i].Type != ScalarType.Float32 || inputs[i].Dimensions is not [var n] || n != dims[1])
                    throw Invalid();
            return x;
        }
        if (op.Windows is not { } pool) throw Invalid();
        return new(x.Type, pool.OutputShape(dims), affineQuantized: true);
    }

    internal static long Work(QuantizedTensorOperation op, TensorSpec output)
    {
        long count = output.IsAffineQuantized ? output.Bytes - output.ParameterBytes :
            output.Type is ScalarType.Int64 or ScalarType.Float64 ? output.Bytes / 8 :
            output.Type == ScalarType.Float32 ? output.Bytes / 4 : output.Bytes;
        if (op.Windows is { } pool)
        {
            foreach (var axis in pool.Axes) count = checked(count * axis.Kernel);
            return count;
        }
        return count * (op.Function switch
        {
            AffineFunction.Quantize or QuantizeWithInputs or ChannelQuantize => 5,
            AffineFunction.Dynamic or WeightQuantize => 7,
            Dequantize => 2,
            BatchNorm => 15,
            _ => 1
        });
    }

    internal static void Run(QuantizedTensorOperation op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        TensorSpec output, Span<byte> result, CancellationToken token)
    {
        if (!Shape(op, inputs).Matches(output)) throw Invalid();
        if ((op.ChannelAxis ?? inputs[0].ChannelAxis) is int axis)
        {
            Channels(op, axis, inputs, data, output, result, token);
            return;
        }
        var bytes = data[0].Span;
        if (!inputs[0].IsAffineQuantized)
        {
            var values = MemoryMarshal.Cast<byte, float>(bytes);
            AffineParameters config = op.Function switch
            {
                QuantizeWithInputs when op.ParameterIndex is int index => new(
                    inputs[1].Type == ScalarType.Float64
                        ? MemoryMarshal.Cast<byte, double>(data[1].Span)[index]
                        : MemoryMarshal.Cast<byte, float>(data[1].Span)[index],
                    MemoryMarshal.Cast<byte, long>(data[2].Span)[index], op.Signed),
                QuantizeWithInputs => new(BitConverter.ToSingle(data[1].Span),
                    inputs[2].Type == ScalarType.Int32 ? BitConverter.ToInt32(data[2].Span) :
                        BitConverter.ToInt64(data[2].Span), op.Signed),
                AffineFunction.Dynamic => AffineParameters.Dynamic(values, op.Signed, token),
            WeightQuantize => WeightRange(values, token),
                _ => new(op.Scale, op.ZeroPoint, op.Signed)
            };
            config.Write(result);
            if (op.Function == FromStorage) bytes.CopyTo(result[PrefixBytes..]);
            else Encode(config, values, result[PrefixBytes..], token);
            return;
        }

        var source = AffineParameters.Read(bytes, op.Signed);
        var raw = bytes[PrefixBytes..];
        if (op.Function == Storage) raw.CopyTo(result);
        else if (op.Function == RowOffsets) CenteredRows(raw, source.ZeroPoint, result, token);
        else if (op.Function == Dequantize)
        {
            Decode(source, raw, MemoryMarshal.Cast<byte, float>(result), token);
        }
        else if (op.Windows is { } pool)
        {
            source.Write(result);
            Maxima(pool, source, inputs[0], output, raw, result[PrefixBytes..], token);
        }
        else
        {
            var destination = new AffineParameters(op.Scale, op.ZeroPoint, op.Signed);
            destination.Write(result);
            int channels = checked((int)inputs[0].Dimensions[1]);
            int size = raw.Length / channels / checked((int)inputs[0].Dimensions[0]);
            for (int i = 0; i < raw.Length; i += size)
            {
                token.ThrowIfCancellationRequested();
                int c = i / size % channels;
                float weight = MemoryMarshal.Cast<byte, float>(data[1].Span)[c];
                float bias = MemoryMarshal.Cast<byte, float>(data[2].Span)[c];
                float mean = MemoryMarshal.Cast<byte, float>(data[3].Span)[c];
                float variance = MemoryMarshal.Cast<byte, float>(data[4].Span)[c];
                if (variance < 0 || !float.IsFinite(variance)) throw Invalid();
                float factor = weight / MathF.Sqrt(variance + (float)op.Epsilon);
                for (int k = i; k < i + size; ++k)
                {
                    if ((k & 4095) == 0) token.ThrowIfCancellationRequested();
                    result[PrefixBytes + k] = destination.Quantize((source.Real(raw[k]) - mean) * factor + bias);
                }
            }
        }
    }

    internal static void Encode(AffineParameters config, ReadOnlySpan<float> values, Span<byte> result,
        CancellationToken token)
    {
        int i = 0;
        if (Avx512F.IsSupported && values.Length >= Vector512<float>.Count)
        {
            var scale = Vector512.Create(1f / (float)config.Scale);
            var zero = Vector512.Create((float)config.ZeroPoint);
            var minimum = Vector512.Create((float)config.Minimum);
            var maximum = Vector512.Create((float)config.Maximum);
            var finite = Vector512.Create(float.MaxValue);
            for (; i <= values.Length - Vector512<float>.Count; i += Vector512<float>.Count)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var lanes = Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(values), (nuint)i);
                if (!Vector512.LessThanOrEqualAll(Vector512.Abs(lanes), finite)) throw Invalid();
                var rounded = Vector512.Round(lanes * scale) + zero;
                var bins = Vector512.ConvertToInt32(Vector512.Min(maximum, Vector512.Max(minimum, rounded)));
                Avx512F.ConvertToVector128Byte(bins).StoreUnsafe(ref MemoryMarshal.GetReference(result), (nuint)i);
            }
        }
        else if (Vector.IsHardwareAccelerated && values.Length >= Vector<byte>.Count)
        {
            var scale = new Vector<float>(1f / (float)config.Scale);
            var zero = new Vector<float>(config.ZeroPoint);
            var minimum = new Vector<float>(config.Minimum);
            var maximum = new Vector<float>(config.Maximum);
            var finite = new Vector<float>(float.MaxValue);
            int width = Vector<float>.Count;
            Vector<int> Bins(ReadOnlySpan<float> input)
            {
                var lanes = new Vector<float>(input);
                if (!Vector.LessThanOrEqualAll(Vector.Abs(lanes), finite)) throw Invalid();
                return Vector.ConvertToInt32(Vector.Min(maximum,
                    Vector.Max(minimum, Vector.Round(lanes * scale) + zero)));
            }
            for (; i <= values.Length - Vector<byte>.Count; i += Vector<byte>.Count)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var low = Vector.Narrow(Bins(values[i..]), Bins(values[(i + width)..]));
                var high = Vector.Narrow(Bins(values[(i + 2 * width)..]), Bins(values[(i + 3 * width)..]));
                // Narrow truncates to the low eight bits after clamping to the signed or unsigned range.
                Vector.AsVectorByte(Vector.Narrow(low, high)).CopyTo(result[i..]);
            }
        }
        for (; i < values.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            result[i] = config.Quantize(values[i]);
        }
    }

    private static void Decode(AffineParameters config, ReadOnlySpan<byte> raw, Span<float> result,
        CancellationToken token)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated && raw.Length >= Vector<byte>.Count)
        {
            // Shift unsigned storage into signed lanes without changing its distance to zero.
            var flip = new Vector<byte>(config.Signed ? (byte)0 : (byte)128);
            var zero = new Vector<int>(config.Signed ? config.ZeroPoint : config.ZeroPoint - 128);
            var scale = new Vector<float>((float)config.Scale);
            int width = Vector<float>.Count;
            for (; i <= raw.Length - Vector<byte>.Count; i += Vector<byte>.Count)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var bins = Vector.AsVectorSByte(new Vector<byte>(raw[i..]) ^ flip);
                Vector.Widen(bins, out var low, out var high);
                Vector.Widen(low, out var a, out var b);
                Vector.Widen(high, out var c, out var d);
                (Vector.ConvertToSingle(a - zero) * scale).CopyTo(result[i..]);
                (Vector.ConvertToSingle(b - zero) * scale).CopyTo(result[(i + width)..]);
                (Vector.ConvertToSingle(c - zero) * scale).CopyTo(result[(i + 2 * width)..]);
                (Vector.ConvertToSingle(d - zero) * scale).CopyTo(result[(i + 3 * width)..]);
            }
        }
        for (; i < raw.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            result[i] = config.Real(raw[i]);
        }
    }

    private static void Maxima(Pooling pool, AffineParameters config, TensorSpec input, TensorSpec output,
        ReadOnlySpan<byte> raw, Span<byte> result, CancellationToken token)
    {
        int rank = pool.Axes.Length;
        int width = 1;
        foreach (var axis in pool.Axes) width = checked(width * (int)axis.Kernel);
        Span<long> origins = stackalloc long[3];
        for (int i = 0; i < result.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            int plane = i;
            for (int d = rank - 1; d >= 0; --d)
            {
                var axis = pool.Axes[d];
                int extent = (int)output.Dimensions[2 + d];
                origins[d] = plane % extent * axis.Stride - axis.Before;
                plane /= extent;
            }
            int maximum = config.Minimum;
            for (int k = 0; k < width; ++k)
            {
                if ((k & 4095) == 0) token.ThrowIfCancellationRequested();
                int offset = plane, step = width;
                for (int d = 0; d < rank; ++d)
                {
                    var axis = pool.Axes[d];
                    step /= (int)axis.Kernel;
                    long source = origins[d] + (k / step % axis.Kernel) * axis.Dilation;
                    long extent = input.Dimensions[2 + d];
                    if ((ulong)source >= (ulong)extent) { offset = -1; break; }
                    offset = checked((int)(offset * extent + source));
                }
                if (offset >= 0) maximum = Math.Max(maximum, config.Raw(raw[offset]));
            }
            result[i] = unchecked((byte)maximum);
        }
    }

    private static InvalidDataException Invalid() => new("Invalid quantized tensor or kernel parameters.");
}
