using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteGPU.Desktop.Services.Inference;

/// <summary>Send large activations in bounded blocks without a second tensor-sized managed allocation.</summary>
internal sealed class IgtContent : HttpContent
{
    private readonly object _data;
    private readonly byte[] _header;
    private readonly int _size;
    internal string Digest { get; }

    internal IgtContent(object data, int[] shape, int maximumBytes)
    {
        var raw = TensorCodec.Raw(data, out int type);
        TensorCodec.Validate(type, shape, raw.Length);
        _header = new byte[TensorCodec.HeaderBytes(shape.Length)];
        if (raw.Length > maximumBytes - _header.Length) throw TensorCodec.Oversize();
        TensorCodec.WriteHeader(_header, type, shape);
        _size = raw.Length;
        _data = data;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(_header);
        hash.AppendData(raw);
        Digest = Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _header.Length + _size;
        return true;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
    {
        await stream.WriteAsync(_header, ct).ConfigureAwait(false);
        if (_size == 0) return;
        if (_data is byte[] bytes)
        {
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            return;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(_size, 65536));
        try
        {
            int offset = 0;
            while (offset < _size)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(_size - offset, buffer.Length);
                TensorCodec.Raw(_data, out _).Slice(offset, count).CopyTo(buffer);
                await stream.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                offset += count;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
