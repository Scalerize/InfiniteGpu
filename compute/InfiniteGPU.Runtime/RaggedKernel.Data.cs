using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.RaggedAction;

namespace InfiniteGPU.Runtime;

internal static partial class RaggedKernel
{
    internal static int PrefixLength(ReadOnlySpan<byte> mask, CancellationToken token)
    {
        int length = 0;
        bool aligned = true;
        for (int j = 0; j < mask.Length; j++)
        {
            if ((j & 4095) == 0) token.ThrowIfCancellationRequested();
            if (mask[j] == 0) continue;
            if (mask[j] != 1) throw Invalid();
            if (length != j) aligned = false;
            length++;
        }
        return aligned ? length : -1;
    }

    // One encoded width, one length per batch entry, then contiguous FP32
    // values. No source pointer, stride or unused memory crosses the group.
    internal static void Run(RaggedBatch op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data, TensorSpec output,
        Span<byte> result, CancellationToken token)
    {
        if (!BitConverter.IsLittleEndian || !Shape(op, inputs).Matches(output)) throw Invalid();
        if (op.IsJagged)
        {
            Jagged(op, inputs, data, result, token);
            return;
        }
        if (op.IsSource)
        {
            Pack(op, inputs, data, result, token);
            return;
        }
        var records = data[op.PackedInput].Span;
        int headerBytes = (op.Batch + 1) * sizeof(int);
        var header = MemoryMarshal.Cast<byte, int>(records[..headerBytes]);
        var lengths = header[1..];
        int width = header[0];
        if (width <= 0 || width > op.Capacity || op.Width != 0 && width != op.Width) throw Invalid();
        int used = 0;
        for (int i = 0; i < lengths.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if ((uint)lengths[i] > (op.Capacity - used) / width) throw Invalid();
            used += lengths[i] * width;
        }

        if (op.Action == RaggedAction.Attention)
        {
            Normalize(inputs[0], lengths, Floats(data[0]), MemoryMarshal.Cast<byte, float>(result), token);
            return;
        }
        if (op.Action is Sizes or Strides or Offsets)
        {
            var words = MemoryMarshal.Cast<byte, long>(result);
            int position = 0;
            for (int i = 0; i < op.Batch; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                if (op.Action == Offsets) words[i] = position;
                else
                {
                    words[2 * i] = op.Action == Sizes ? lengths[i] : width;
                    words[2 * i + 1] = op.Action == Sizes ? width : 1;
                }
                position += lengths[i] * width;
            }
            return;
        }
        var values = MemoryMarshal.Cast<byte, float>(records[headerBytes..]);
        if (op.Action == ToPadded)
        {
            var dst = MemoryMarshal.Cast<byte, float>(result);
            int cursor = 0;
            int volume = op.Width * op.Extent;
            for (int i = 0; i < lengths.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                if (lengths[i] > op.Extent) throw Invalid();
                int count = lengths[i] * width;
                var target = dst.Slice(i * volume, volume);
                values.Slice(cursor, count).CopyTo(target);
                target[count..].Fill(op.Padding);
                cursor += count;
            }
            return;
        }
        result.Clear();
        records[..headerBytes].CopyTo(result);
        var payload = MemoryMarshal.Cast<byte, float>(result[headerBytes..]);
        if (op.Action == SumGradient)
        {
            var grad = MemoryMarshal.Cast<byte, int>(data[0].Span[..headerBytes]);
            if (grad[0] != 1 || !grad[1..].SequenceEqual(lengths)) throw Invalid();
            var gradient = MemoryMarshal.Cast<byte, float>(data[0].Span[headerBytes..]);
            for (int i = 0; i < used / width; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                payload.Slice(i * width, width).Fill(gradient[i]);
            }
            return;
        }
        int start = 0;
        for (int i = 0; i < lengths.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            int count = lengths[i] * width;
            if (op.Action == Example)
            {
                int padded = (int)inputs[0].Dimensions[1];
                if (lengths[i] > padded || inputs[0].Dimensions[2] != width) throw Invalid();
                Floats(data[0]).Slice(i * padded * width, count).CopyTo(payload[start..]);
            }
            else if (i == op.Index)
            {
                if (lengths[i] != inputs[0].Dimensions[0] || inputs[0].Dimensions[1] != width) throw Invalid();
                Floats(data[0]).CopyTo(payload[start..]);
            }
            start += count;
        }
    }

    private static void Pack(RaggedBatch op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        Span<byte> result, CancellationToken token)
    {
        result.Clear();
        int headerBytes = (op.Batch + 1) * sizeof(int);
        var header = MemoryMarshal.Cast<byte, int>(result[..headerBytes]);
        var payload = MemoryMarshal.Cast<byte, float>(result[headerBytes..]);
        bool buffer = op.Action == RaggedAction.Buffer;
        var sizes = buffer || op.Action == Padded ? Longs(data[1]) : default;
        var strides = buffer ? Longs(data[2]) : default;
        var offsets = buffer ? Longs(data[3]) : default;
        long width = buffer ? sizes[1] : op.Width;
        if (width < 1 || width > op.Capacity) throw Invalid();
        header[0] = (int)width;
        int cursor = 0;
        for (int i = 0; i < op.Batch; ++i)
        {
            token.ThrowIfCancellationRequested();
            int maximum = op.Action switch
            {
                RaggedAction.List => (int)inputs[i].Dimensions[0],
                RaggedAction.Buffer => (int)((payload.Length - cursor) / width),
                _ => (int)inputs[0].Dimensions[1]
            };
            int length = maximum;
            if (op.Action == Masked)
            {
                var mask = data[1].Span.Slice(i * maximum, maximum);
                length = PrefixLength(mask, token);
                if (length < 0) throw Invalid();
            }
            else if (!sizes.IsEmpty)
            {
                if ((ulong)sizes[2 * i] > (ulong)maximum || sizes[2 * i + 1] != width) throw Invalid();
                length = (int)sizes[2 * i];
                if (buffer && (strides[2 * i] != width || strides[2 * i + 1] != 1 || offsets[i] != cursor))
                    throw Invalid();
            }
            header[i + 1] = length;
            int count = checked(length * (int)width);
            if (count > payload.Length - cursor) throw Invalid();
            if (!buffer)
            {
                var source = op.Action == RaggedAction.List ? Floats(data[i]) :
                    Floats(data[0]).Slice(i * maximum * (int)width, count);
                source.CopyTo(payload[cursor..]);
            }
            cursor += count;
        }
        if (buffer)
        {
            if (cursor != payload.Length) throw Invalid();
            Floats(data[0]).CopyTo(payload);
        }
    }

    // Only the square corresponding to each sequence participates in CPU
    // attention. In particular padding and entirely masked rows remain zero.
    private static void Normalize(TensorSpec shape, ReadOnlySpan<int> lengths, ReadOnlySpan<float> input,
        Span<float> output, CancellationToken token)
    {
        int heads = (int)shape.Dimensions[1], n = (int)shape.Dimensions[2];
        output.Clear();
        for (int batch = 0; batch < lengths.Length; ++batch)
        {
            int length = lengths[batch];
            if (length > n) throw Invalid();
            for (int h = 0; h < heads; ++h)
            {
                token.ThrowIfCancellationRequested();
                for (int row = 0; row < length; ++row)
                {
                    if ((row & 31) == 0) token.ThrowIfCancellationRequested();
                    int start = ((batch * heads + h) * n + row) * n;
                    var x = input.Slice(start, length);
                    var y = output.Slice(start, length);
                    TensorPrimitives.Subtract(x, TensorPrimitives.Max(x), y);
                    TensorPrimitives.Exp(y, y);
                    float sum = TensorPrimitives.Sum(y);
                    if (!(sum > 0) || !float.IsFinite(sum)) throw Invalid();
                    TensorPrimitives.Divide(y, sum, y);
                }
            }
        }
    }

    private static ReadOnlySpan<float> Floats(ReadOnlyMemory<byte> value)
        => MemoryMarshal.Cast<byte, float>(value.Span);
    private static ReadOnlySpan<long> Longs(ReadOnlyMemory<byte> value)
        => MemoryMarshal.Cast<byte, long>(value.Span);
}
