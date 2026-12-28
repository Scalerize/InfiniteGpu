using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteGPU.Desktop.Services.Inference;

/// <summary>Measure and hash a typed JSON tensor with bounded memory. Azure requires Content-Length.</summary>
internal sealed class JsonTensorContent : HttpContent
{
    private readonly OnnxInferenceOutput _output;
    private readonly long _length;
    internal string Digest { get; }
    internal string? InlinePayload { get; }

    internal JsonTensorContent(OnnxInferenceOutput output, int maximumBytes, int inlineLimit, CancellationToken ct)
    {
        _output = output;
        using var inline = new MemoryStream();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var block in JsonTensor.Blocks(output, ct))
        {
            _length += block.Length;
            if (_length > maximumBytes) throw TensorCodec.Oversize();
            hash.AppendData(block.Span);
            if (_length <= inlineLimit) inline.Write(block.Span);
        }
        if (_length <= inlineLimit)
            InlinePayload = Encoding.UTF8.GetString(inline.GetBuffer(), 0, (int)inline.Length);
        Digest = Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _length;
        return true;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
    {
        foreach (var block in JsonTensor.Blocks(_output, ct))
            await stream.WriteAsync(block, ct).ConfigureAwait(false);
    }
}
