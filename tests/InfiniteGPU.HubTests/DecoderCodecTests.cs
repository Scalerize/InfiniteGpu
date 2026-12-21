using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Transport;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class DecoderCodecTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(17)]
    [InlineData(31)]
    [InlineData(5120)]
    [InlineData(65536)]
    public void NativeValuesAreLosslessIncludingSignedZerosSubnormalsAndNaNs(int size)
    {
        var floats = Enumerable.Range(0, size).Select(i => BitConverter.Int32BitsToSingle(i << 16)).ToArray();
        var request = new DecoderRequest(DecoderOp.Decode, Guid.NewGuid(), Activations: floats, SkipProjection: true);
        var bytes = DecoderCodec.Encode(request, compact: true);
        Assert.Equal(48 + 2 * size, bytes.Length);
        var restored = DecoderCodec.ReadRequest(bytes, 48 + 4 * size);
        Assert.True(restored.SkipProjection);
        Assert.Equal(request.Session, restored.Session);
        CheckBits(floats, restored.Activations!);
        var response = DecoderCodec.Encode(new DecoderReply(3, floats, 555, 3.25f, 4, 5, [1, 2, 3]), 17.5f, compact: true);
        Assert.Equal(48 + 2 * size + 3, response.Length);
        var decoded = DecoderCodec.ReadReply(response, out var work);
        CheckBits(floats, decoded.Activations!);
        Assert.Equal(17.5f, work);
        Assert.Equal(new byte[] { 1, 2, 3 }, decoded.Checkpoint);
        Assert.Equal(555, decoded.TokenId);
    }

    [Fact]
    public void OneFullPrecisionValuePreservesTheEntireOriginalFrame()
    {
        var values = new float[129];
        foreach (int i in new[] { 0, 7, 45, 93, 128 })
        {
            values[i] = BitConverter.Int32BitsToSingle(unchecked((int)0x3f800001));
            var request = new DecoderRequest(DecoderOp.Backward, Guid.NewGuid(), Activations: values);
            Assert.Equal(DecoderCodec.Encode(request), DecoderCodec.Encode(request, compact: true));
            values[i] = 0;
        }
    }

    [Fact]
    public void FlagsAndExpandedLengthAreValidatedBeforeAllocation()
    {
        var frame = DecoderCodec.Encode(new DecoderRequest(DecoderOp.Forward, Guid.NewGuid(),
            Activations: new float[18], SequenceLengths: [2, 4]), compact: true);
        var input = DecoderCodec.ReadRequest(frame);
        Assert.Equal([2, 4], input.SequenceLengths!);
        Assert.Equal(18, input.Activations!.Length);
        Assert.Throws<InvalidDataException>(() => DecoderCodec.ReadRequest(frame, 48 + 18 * 4 + 8 - 1));
        frame[35] |= 0x80;
        Assert.Throws<InvalidDataException>(() => DecoderCodec.ReadRequest(frame));
        frame[35] = 3;
        Assert.Throws<InvalidDataException>(() => DecoderCodec.ReadRequest(frame));
        var empty = DecoderCodec.Encode(new DecoderReply());
        empty[35] = 2;
        Assert.Throws<InvalidDataException>(() => DecoderCodec.ReadReply(empty));
    }

    [Fact]
    public async Task OutboundBuffersLiveThroughTheAwaitAndAreScrubbedOnSendFailure()
    {
        await using var target = new InspectChannel();
        float[] values = new float[257];
        values[2] = 2;
        var request = new DecoderRequest(DecoderOp.Decode, Guid.NewGuid(), Activations: values);
        int length = await DecoderCodec.SendRequestAsync(target, request, true, default);
        Assert.Equal(48 + 2 * values.Length, length);
        Assert.Equal(DecoderCodec.Encode(request, true), target.Copied);
        Assert.False(target.Borrowed.Span.ContainsAnyExcept((byte)0));
        target.Throw = true;
        await Assert.ThrowsAsync<IOException>(() => DecoderCodec.SendReplyAsync(target, new DecoderReply(1, values), 0, true, default).AsTask());
        Assert.False(target.Borrowed.Span.ContainsAnyExcept((byte)0));
    }

    private static void CheckBits(float[] expected, float[] actual) =>
        Assert.True(MemoryMarshal.AsBytes<float>(expected).SequenceEqual(MemoryMarshal.AsBytes<float>(actual)));

    private sealed class InspectChannel : IMessageChannel
    {
        public long SentBytes => 0;
        public long ReceivedBytes => 0;
        public ReadOnlyMemory<byte> Borrowed { get; private set; }
        public byte[]? Copied { get; private set; }
        public bool Throw { get; set; }
        public async ValueTask SendAsync(MessageKind kind, ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            await Task.Yield();
            Borrowed = bytes;
            Copied = bytes.ToArray();
            if (Throw) throw new IOException();
        }
        public ValueTask<Message> ReceiveAsync(int maxBytes, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
