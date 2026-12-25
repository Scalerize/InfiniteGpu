using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace InfiniteGPU.Compute.Models;

/// <summary>Little-endian GGUF reader. With an unknown header length a remote probe reads at most
/// the lower bound of the remaining descriptors, so even the final request stops before tensor data.</summary>
internal sealed class GgufReader(long start, long limit, Func<long, Memory<byte>, CancellationToken, Task> read,
    CancellationToken ct) : IDisposable
{
    private static readonly UTF8Encoding Strict = new(false, true);
    private byte[] _buffer = ArrayPool<byte>.Shared.Rent(24);
    private int _offset;
    private int _length;
    private long _position = start;
    public long Position => _position;
    public long Left => limit - _position;
    public long Guaranteed { get; set; }
    // Unknown until the last metadata key has been parsed. Rounding up is then safe because
    // the first tensor starts on an alignment boundary, even in a file with no padding.
    public int Alignment { get; set; } = 1;
    public void Dispose() => ArrayPool<byte>.Shared.Return(_buffer);

    private async ValueTask EnsureAsync(int count)
    {
        if (count < 0 || count > Left || Guaranteed < 0 || Guaranteed > Left - count)
            throw new InvalidDataException("Truncated or oversized GGUF header.");
        int buffered = _length - _offset;
        if (count <= buffered) return;
        ct.ThrowIfCancellationRequested();
        long end = checked((_position + count + Guaranteed + Alignment - 1) & -(long)Alignment);
        if (end > limit) throw new InvalidDataException("Truncated or oversized GGUF header.");
        int window = checked((int)(end - _position));
        if (window > _buffer.Length)
        {
            byte[] enlarged = ArrayPool<byte>.Shared.Rent(window);
            _buffer.AsSpan(_offset, buffered).CopyTo(enlarged);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = enlarged;
        }
        else if (buffered > 0) _buffer.AsSpan(_offset, buffered).CopyTo(_buffer);
        _offset = 0;
        _length = window;
        await read(_position + buffered, _buffer.AsMemory(buffered, _length - buffered), ct).ConfigureAwait(false);
    }

    private ReadOnlySpan<byte> Take(int length)
    {
        var bytes = _buffer.AsSpan(_offset, length);
        _offset += length;
        _position += length;
        return bytes;
    }

    public async ValueTask<ulong> IntegerAsync(int width)
    {
        if (width > _length - _offset) await EnsureAsync(width).ConfigureAwait(false);
        var bytes = Take(width);
        return width switch
        {
            1 => bytes[0], 2 => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
            4 => BinaryPrimitives.ReadUInt32LittleEndian(bytes), 8 => BinaryPrimitives.ReadUInt64LittleEndian(bytes),
            _ => throw new InvalidDataException("Invalid GGUF number.")
        };
    }

    public async ValueTask<int> CountAsync(int width, int minimum)
    {
        ulong value = await IntegerAsync(width).ConfigureAwait(false);
        if (value > int.MaxValue || (long)value * minimum > Left - Guaranteed)
            throw new InvalidDataException("Invalid GGUF element count.");
        return (int)value;
    }

    public async ValueTask<string> TextAsync(bool readText = true)
    {
        int n = await CountAsync(8, 1).ConfigureAwait(false);
        if (!readText)
        {
            Skip(n);
            return "";
        }
        if (n > _length - _offset) await EnsureAsync(n).ConfigureAwait(false);
        return Strict.GetString(Take(n));
    }

    public void Skip(long bytes)
    {
        if (bytes < 0 || bytes > Left - Guaranteed) throw new InvalidDataException("Invalid GGUF offset.");
        _position += bytes;
        _offset = (int)Math.Min(_length, _offset + bytes);
    }
}
