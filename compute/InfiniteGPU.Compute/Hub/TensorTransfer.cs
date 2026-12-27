using System.Buffers;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Convert the selected rows directly into a native stage file. Both buffers together
/// fit in one conversion tile even when a kernel spans multiple source chunks.</summary>
internal sealed class TensorTransfer(HubClient.RangeReader reader, WeightSlice tensor)
{
    internal delegate ValueTask Write(long offset, ReadOnlyMemory<byte> data, CancellationToken ct);
    private const int Tile = PipelinePlanner.ConversionBufferBytes / 2;
    private readonly TensorPart[]? _parts = tensor.SourceLayout?.Parts;
    private int _index;
    private long _remaining = tensor.SourceLayout?.Parts?[0].Length ?? tensor.SourceLayout?.SpanBytes(tensor) ?? tensor.Length;
    private readonly long _stride = tensor.SourceLayout?.Stride ?? 0;
    private long _rows;
    private long _rowRemaining;
    private byte[]? _gap;

    internal static bool NeedsScratch(WeightSlice weight) =>
        weight.SourceLayout?.Kernel == true && weight.Dimensions.Length > 2 && weight.Length > Tile;

    internal async ValueTask CopyAsync(Write write, FileStream target, long targetOffset, CancellationToken ct)
    {
        bool transpose = tensor.SourceLayout?.Kernel == true;
        int capacity = (int)Math.Min(tensor.Length, transpose ? Tile : 256 * 1024);
        var input = ArrayPool<byte>.Shared.Rent(capacity);
        byte[]? output = null;
        try
        {
            if (tensor.SourceLayout?.Split == true)
                reader.Select(tensor.Offset, checked(tensor.Offset + _remaining - 1));
            await SkipAsync(tensor.Offset, input);
            if (!transpose)
            {
                for (long offset = 0; offset < tensor.Length;)
                {
                    int count = (int)Math.Min(tensor.Length - offset, capacity);
                    await ReadAsync(input.AsMemory(0, count));
                    await write(offset, input.AsMemory(0, count), ct);
                    offset += count;
                }
                return;
            }

            output = ArrayPool<byte>.Shared.Rent(capacity);
            int size = checked((int)TensorSource.ByteLength(tensor.DType, []));
            long channels = tensor.Dimensions[0], inputs = tensor.Dimensions[1];
            long spatial = tensor.Length / size / channels / inputs;
            if (tensor.Length <= capacity)
            {
                await ReadAsync(input.AsMemory(0, capacity));
                Permute(input, output, size, (int)channels, (int)inputs, (int)spatial);
                await write(0, output.AsMemory(0, capacity), ct);
                return;
            }

            if (spatial <= capacity / size && channels <= capacity / size)
            {
                await WritePlanesAsync(input, output, size, (int)channels, inputs, (int)spatial, target, targetOffset,
                    write, ct);
                return;
            }

            // Kernels too wide for even one contiguous row still have a bounded streaming path.
            for (long first = 0; first < tensor.Length;)
            {
                int length = (int)Math.Min(capacity, tensor.Length - first);
                await ReadAsync(input.AsMemory(0, length));
                for (int i = 0; i < length; i += size)
                {
                    long source = (first + i) / size;
                    long position = ((source % channels * inputs + source / channels % inputs) * spatial +
                        source / channels / inputs) * size;
                    await write(position, input.AsMemory(i, size), ct);
                }
                first += length;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(input);
            if (output != null) ArrayPool<byte>.Shared.Return(output);
            if (_gap != null) ArrayPool<byte>.Shared.Return(_gap, clearArray: true);
            await reader.FinishRowsAsync();
        }
    }

    // Transpose each [input, output] plane by stripes. For multi-plane kernels, store tiles as
    // [spatial, rows] inside the unfinished destination, then transpose each tile once in place.
    // This avoids random writes per scalar without extra disk space or another network pass.
    private async ValueTask WritePlanesAsync(byte[] input, byte[] output, int size, int width, long inputs,
        int spatial, FileStream target, long targetOffset, Write write, CancellationToken ct)
    {
        int height = Tile / size / width, block = Tile / size / spatial;
        long elements = width * inputs;
        for (int plane = 0; plane < spatial; plane++)
        for (long first = 0; first < inputs;)
        {
            int rows = (int)Math.Min(height, inputs - first);
            await ReadAsync(input.AsMemory(0, rows * width * size));
            Permute(input, output, size, width, rows, 1);
            for (int channel = 0; channel < width; channel++)
            {
                long position = channel * inputs + first;
                var data = output.AsMemory(channel * rows * size, rows * size);
                if (spatial == 1) await write(position * size, data, ct);
                else while (data.Length > 0)
                {
                    long start = position - position % block;
                    int count = (int)Math.Min(block, elements - start);
                    int index = (int)(position - start);
                    int n = Math.Min(data.Length / size, count - index);
                    long offset = (start * spatial + plane * count + index) * size;
                    await RandomAccess.WriteAsync(target.SafeFileHandle, data[..(n * size)], checked(targetOffset + offset), ct);
                    data = data[(n * size)..];
                    position += n;
                }
            }
            first += rows;
        }
        if (spatial == 1) return;
        for (long start = 0; start < elements; start += block)
        {
            int count = (int)Math.Min(block, elements - start);
            int length = count * spatial * size;
            long offset = start * spatial * size;
            for (int done = 0; done < length;)
            {
                int n = await RandomAccess.ReadAsync(target.SafeFileHandle, input.AsMemory(done, length - done),
                    checked(targetOffset + offset + done), ct);
                if (n == 0) throw TensorSource.Invalid();
                done += n;
            }
            Permute(input, output, size, count, spatial, 1);
            await write(offset, output.AsMemory(0, length), ct);
        }
    }

    private ValueTask ReadAsync(Memory<byte> data) =>
        _stride == 0 ? ReadPhysicalAsync(data) : ReadColumnsAsync(data);

    private async ValueTask ReadColumnsAsync(Memory<byte> data)
    {
        long height = tensor.SourceLayout!.StrideRows;
        long width = tensor.Length / height;
        long gap = _stride - width;
        // Avoid thousands of HTTP round trips for narrow rows. For short
        // matrices or widely spaced stripes request only the assigned bytes.
        bool separate = _parts == null && (height <= TensorSource.SeparateRows || gap >= TensorSource.SeparateGap);
        while (!data.IsEmpty)
        {
            if (_rowRemaining == 0)
            {
                if (_rows >= height || gap <= 0) throw TensorSource.Invalid();
                if (separate)
                {
                    long start = checked(tensor.Offset + _rows * _stride);
                    if (_rows == 0 && height > TensorSource.SeparateRows)
                        reader.ScheduleRows(start, _stride, width, height);
                    reader.Select(start, checked(start + width - 1));
                    _remaining = width;
                }
                else if (_rows > 0)
                {
                    _gap ??= ArrayPool<byte>.Shared.Rent((int)Math.Min(gap, 256 * 1024));
                    for (long left = gap; left > 0;)
                    {
                        int skip = (int)Math.Min(left, _gap.Length);
                        await ReadPhysicalAsync(_gap.AsMemory(0, skip));
                        left -= skip;
                    }
                }
                _rows++;
                _rowRemaining = width;
            }
            int count = (int)Math.Min(_rowRemaining, data.Length);
            await ReadPhysicalAsync(data[..count]);
            _rowRemaining -= count;
            data = data[count..];
        }
    }

    private async ValueTask ReadPhysicalAsync(Memory<byte> data)
    {
        while (!data.IsEmpty)
        {
            if (_remaining == 0)
            {
                if (_parts == null || ++_index >= _parts.Length) throw TensorSource.Invalid();
                var part = _parts[_index];
                _remaining = part.Length;
                if (tensor.SourceLayout?.Split == true) reader.Select(part.Start, checked(part.Start + _remaining - 1));
                else await SkipAsync(part.Start, data);
            }
            int read = await reader.ReadAsync(data[..(int)Math.Min(_remaining, data.Length)]);
            _remaining -= read;
            data = data[read..];
        }
    }

    private async ValueTask SkipAsync(long offset, Memory<byte> scratch)
    {
        if (reader.Position > offset) throw TensorSource.Invalid();
        while (reader.Position < offset)
            await reader.ReadAsync(scratch[..(int)Math.Min(offset - reader.Position, scratch.Length)]);
    }

    internal static void Permute(ReadOnlyMemory<byte> input, Memory<byte> output, int size, int channels, int inputs, int spatial)
    {
        switch (size)
        {
            case 1: Copy<byte>(); break;
            case 2: Copy<ushort>(); break;
            case 4: Copy<uint>(); break;
            case 8: Copy<ulong>(); break;
            default: throw TensorSource.Invalid();
        }

        void Copy<T>() where T : unmanaged
        {
            var source = MemoryMarshal.Cast<byte, T>(input.Span);
            var target = MemoryMarshal.Cast<byte, T>(output.Span);
            for (int k = 0; k < spatial; k++)
            for (int first = 0; first < inputs; first += 32)
            for (int channel = 0; channel < channels; channel++)
            {
                int end = Math.Min(inputs, first + 32);
                int from = (k * inputs + first) * channels + channel;
                int to = (channel * inputs + first) * spatial + k;
                for (int i = first; i < end; i++, from += channels, to += spatial)
                    target[to] = source[from];
            }
        }
    }
}
