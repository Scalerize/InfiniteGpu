using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Threading.Channels;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Peer;
using Xunit;

namespace InfiniteGPU.PeerTests;

public sealed class ActivationTransferTests : IDisposable
{
    private const int Block = ActivationTransfer.FrameBytes;
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("InfiniteGPU-Peer-");
    private string Target => Path.Combine(_root.FullName, "input.activation");
    private CancellationToken Token => _stop.Token;

    public void Dispose()
    {
        _stop.Dispose();
        File.Delete(Target);
        _root.Delete();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(Block)]
    [InlineData(2 * Block + 11)]
    [InlineData(19 * Block - 1)]
    public async Task RoundTripPreservesAllBytesAcrossFragmentsAndFrames(int size)
    {
        var data = Data(size);
        var digest = Digest(data);
        await using var peers = await LocalPeers.ConnectAsync(Token);
        using var source = new ShortReads(data);
        await Task.WhenAll(ActivationTransfer.SendAsync(peers.Sender, source, size, digest, Token),
            ActivationTransfer.ReceiveAsync(peers.Receiver, Target, size, digest.ToLowerInvariant(), Token));
        Assert.True(source.CanRead);
        Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(Target)));
        Assert.True(peers.Sender.SentBytes > size);
        Assert.Equal(peers.Sender.SentBytes, peers.Receiver.ReceivedBytes);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(Block - 16)]
    [InlineData(Block)]
    [InlineData(3 * Block + 91)]
    public async Task ReceiptTravelsWithTheFinalBlockAndNeverEntersTheFile(int size)
    {
        var data = Data(size);
        var digest = Digest(data);
        var receipt = Guid.NewGuid();
        await using var peers = await LocalPeers.ConnectAsync(Token);
        using var source = new ShortReads(data);
        int deliveries = 0;
        await Task.WhenAll(ActivationTransfer.SendAsync(peers.Sender, source, size, digest, Token, receipt),
            ActivationTransfer.ReceiveAsync(peers.Receiver, Target, size, digest, Token, (proof, _) =>
            {
                Assert.Equal(receipt, proof);
                Interlocked.Increment(ref deliveries);
                return Task.FromResult(true);
            }));
        Assert.Equal(1, deliveries);
        Assert.Equal(data, File.ReadAllBytes(Target));
    }

    [Fact]
    public async Task ConfirmedCopySurvivesDisconnectBeforeFinalAck()
    {
        var proof = Guid.NewGuid();
        await using var peers = await LocalPeers.ConnectAsync(Token);
        var receive = ActivationTransfer.ReceiveAsync(peers.Receiver, Target, 1, Digest([9]), Token, async (id, _) =>
        {
            Assert.Equal(proof, id);
            await peers.Sender.DisposeAsync();
            return true;
        });
        (await peers.Sender.ReceiveAsync(64, Token)).Ensure(MessageKind.Execute);
        await peers.Sender.SendAsync(MessageKind.Result, new byte[] { 9 }.Concat(proof.ToByteArray()).ToArray(), Token);
        await receive;
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(Target));
    }

    [Fact]
    public async Task ACommittedInputRemainsAvailableWhenTheSenderNeverFinishes()
    {
        await using var peers = await LocalPeers.ConnectAsync(Token);
        var proof = Guid.NewGuid();
        var receive = ActivationTransfer.ReceiveAsync(peers.Receiver, Target, 1, Digest([9]), Token,
            (id, _) => Task.FromResult(id == proof), TimeSpan.FromMilliseconds(100));
        (await peers.Sender.ReceiveAsync(64, Token)).Ensure(MessageKind.Execute);
        await peers.Sender.SendAsync(MessageKind.Result, new byte[] { 9 }.Concat(proof.ToByteArray()).ToArray(), Token);
        (await peers.Sender.ReceiveAsync(sizeof(long), Token)).Ensure(MessageKind.Execute);
        await receive.WaitAsync(TimeSpan.FromSeconds(2), Token);
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(Target));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorruptOrUnconfirmedTransfersNeverPublishAFile(bool corrupt)
    {
        await using var peers = await LocalPeers.ConnectAsync(Token);
        bool called = false;
        var receive = ActivationTransfer.ReceiveAsync(peers.Receiver, Target, 1, Digest([9]), Token, (_, _) =>
        {
            called = true;
            return Task.FromResult(false);
        });
        (await peers.Sender.ReceiveAsync(64, Token)).Ensure(MessageKind.Execute);
        var bytes = new byte[] { corrupt ? (byte)8 : (byte)9 }.Concat(Guid.NewGuid().ToByteArray()).ToArray();
        await peers.Sender.SendAsync(MessageKind.Result, bytes, Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => receive);
        Assert.False(File.Exists(Target));
        Assert.Equal(!corrupt, called);
    }

    [Fact]
    public async Task DirectFileTransferCanFinishWhileTheUploadReaderIsPaused()
    {
        var path = Path.Combine(_root.FullName, "result.bin");
        var data = Data(3 * Block + 3);
        var digest = Digest(data);
        try
        {
            await File.WriteAllBytesAsync(path, data, Token);
            await using var upload = File.OpenRead(path);
            await upload.ReadExactlyAsync(new byte[73], Token);
            await using var source = File.OpenRead(path);
            await using var peers = await LocalPeers.ConnectAsync(Token);
            await Task.WhenAll(ActivationTransfer.SendAsync(peers.Sender, source, data.Length, digest, Token),
                ActivationTransfer.ReceiveAsync(peers.Receiver, Target, data.Length, digest, Token));
            Assert.Equal(73, upload.Position);
            Assert.Equal(data.Length, source.Position);
            Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(Target)));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task RefusesRelayBeforeReadingOrCreatingAnyFile()
    {
        var signals = Channel.CreateBounded<Message>(1);
        await using var relay = new LocalPeers.Signal(signals.Reader, signals.Writer);
        using var source = new MemoryStream([1]);
        Assert.False(ActivationTransfer.IsDirect(relay));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ActivationTransfer.SendAsync(relay, source, 1, Digest([1]), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ActivationTransfer.ReceiveAsync(relay, Target, 1, Digest([1]), Token));
        Assert.Equal(0, source.Position);
        Assert.Equal(0, relay.SentBytes);
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public async Task InvalidDescriptorAndExistingDestinationAreUntouched()
    {
        await using var peers = await LocalPeers.ConnectAsync(Token);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            ActivationTransfer.ReceiveAsync(peers.Receiver, Target, 0, Digest([]), Token));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ActivationTransfer.ReceiveAsync(peers.Receiver, Target, long.MaxValue, new string('z', 64), Token));
        Assert.False(File.Exists(Target));
        File.WriteAllBytes(Target, [73]);
        await Assert.ThrowsAnyAsync<IOException>(() =>
            ActivationTransfer.ReceiveAsync(peers.Receiver, Target, 1, Digest([1]), Token));
        Assert.Equal(new byte[] { 73 }, File.ReadAllBytes(Target));
        Assert.Equal(0, peers.Receiver.SentBytes);
    }

    [Fact]
    public async Task DifferentAssignmentsNeverStartTheTransfer()
    {
        await using var peers = await LocalPeers.ConnectAsync(Token);
        using var source = new MemoryStream([1, 2]);
        await peers.Receiver.SendAsync(MessageKind.Execute, Header(2, Digest([3, 4])), Token);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ActivationTransfer.SendAsync(peers.Sender, source, 2, Digest([1, 2]), Token));
        Assert.Equal(0, source.Position);
        Assert.Equal(0, peers.Sender.SentBytes);
    }

    [Fact]
    public async Task SenderChecksTruncationTrailingDataAndContentBeforeReleasingItsFinalFrame()
    {
        await using var peers = await LocalPeers.ConnectAsync(Token);
        var digest = Digest([1, 2, 3]);
        using var tooLong = new MemoryStream([1, 2, 3, 4]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ActivationTransfer.SendAsync(peers.Sender, tooLong, 3, digest, Token));
        Assert.Equal(0, tooLong.Position);

        async Task Send(byte[] data)
        {
            using var stream = new ShortReads(data);
            await peers.Receiver.SendAsync(MessageKind.Execute, Header(3, digest), Token);
            await ActivationTransfer.SendAsync(peers.Sender, stream, 3, digest, Token);
        }

        await Assert.ThrowsAsync<EndOfStreamException>(() => Send([1, 2]));
        await Assert.ThrowsAsync<InvalidDataException>(() => Send([1, 2, 3, 4]));
        await Assert.ThrowsAsync<InvalidDataException>(() => Send([1, 2, 9]));
        Assert.Equal(0, peers.Sender.SentBytes);
    }

    [Fact]
    public async Task ReceiverRejectsTrailingDataAfterTheAdvertisedLength()
    {
        await using var peers = await LocalPeers.ConnectAsync(Token);
        var receive = ActivationTransfer.ReceiveAsync(peers.Receiver, Target, 1, Digest([9]), Token);
        (await peers.Sender.ReceiveAsync(64, Token)).Ensure(MessageKind.Execute);
        await peers.Sender.SendAsync(MessageKind.Result, new byte[] { 9 }, Token);
        (await peers.Sender.ReceiveAsync(sizeof(long), Token)).Ensure(MessageKind.Execute);
        await peers.Sender.SendAsync(MessageKind.Result, new byte[] { 8 }, Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => receive);
        Assert.False(File.Exists(Target));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task TruncatedCorruptAndOversizedBlocksAreRemoved(int size)
    {
        await using var peers = await LocalPeers.ConnectAsync(Token);
        var digest = Digest([1, 2, 3]);
        var receive = ActivationTransfer.ReceiveAsync(peers.Receiver, Target, 3, digest, Token);
        var request = await peers.Sender.ReceiveAsync(64, Token);
        Assert.Equal(MessageKind.Execute, request.Kind);
        Assert.Equal(Header(3, digest), request.Body);
        await peers.Sender.SendAsync(MessageKind.Result, new byte[size], Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => receive);
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public async Task ReceiverCancellationRemovesAnAlreadyWrittenBlock()
    {
        await using var peers = await LocalPeers.ConnectAsync(Token);
        var receive = ActivationTransfer.ReceiveAsync(peers.Receiver, Target, Block + 11, Digest([]), Token);
        (await peers.Sender.ReceiveAsync(64, Token)).Ensure(MessageKind.Execute);
        await peers.Sender.SendAsync(MessageKind.Result, new byte[Block], Token);
        var receipt = await peers.Sender.ReceiveAsync(sizeof(long), Token);
        Assert.Equal(Block, BinaryPrimitives.ReadInt64LittleEndian(receipt.Body));
        _stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive);
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public async Task SenderDoesNotReadPastTheTwoOutstandingCredits()
    {
        var data = Data(4 * Block);
        await using var peers = await LocalPeers.ConnectAsync(Token);
        using var source = new MemoryStream(data);
        var send = ActivationTransfer.SendAsync(peers.Sender, source, data.Length, Digest(data), Token);
        await peers.Receiver.SendAsync(MessageKind.Execute, Header(data.Length, Digest(data)), Token);
        for (int i = 0; i < 2; i++)
            (await peers.Receiver.ReceiveAsync(Block, Token)).Ensure(MessageKind.Result);
        Assert.Equal(2L * Block, source.Position);
        _stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
    }

    [Fact]
    public async Task InvalidCreditStopsTheSender()
    {
        await using var peers = await LocalPeers.ConnectAsync(Token);
        using var source = new MemoryStream([1]);
        var send = ActivationTransfer.SendAsync(peers.Sender, source, 1, Digest([1]), Token);
        await peers.Receiver.SendAsync(MessageKind.Execute, Header(1, Digest([1])), Token);
        (await peers.Receiver.ReceiveAsync(1, Token)).Ensure(MessageKind.Result);
        await peers.Receiver.SendAsync(MessageKind.Execute, new byte[sizeof(long)], Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => send);
    }

    [Fact]
    public async Task LanguageChannelRetainsItsOwnFrameLimitAndRoundTrip()
    {
        const int frame = 50000;
        await using var peers = await LocalPeers.ConnectAsync(Token, frame);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ActivationTransfer.ReceiveAsync(peers.Receiver, Target, 1, Digest([1]), Token));
        var data = Data(frame);
        await peers.Sender.SendAsync(MessageKind.Execute, data, Token);
        var input = await peers.Receiver.ReceiveAsync(frame, Token);
        input.Ensure(MessageKind.Execute);
        await peers.Receiver.SendAsync(MessageKind.Result, input.Body, Token);
        var output = await peers.Sender.ReceiveAsync(frame, Token);
        output.Ensure(MessageKind.Result);
        Assert.Equal(data, output.Body);
        var end = peers.Sender.SendAsync(MessageKind.Finish, default, Token);
        (await peers.Receiver.ReceiveAsync(0, Token)).Ensure(MessageKind.Finish);
        await end;
    }

    private static byte[] Header(long bytes, string digest)
    {
        var header = new byte[45];
        "IGPA\u0001"u8.CopyTo(header);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(5), bytes);
        Convert.FromHexString(digest).CopyTo(header, 13);
        return header;
    }

    private static byte[] Data(int size)
    {
        var payload = new byte[size];
        new Random(231).NextBytes(payload);
        return payload;
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private sealed class ShortReads(byte[] content) : MemoryStream(content, false)
    {
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length > Block) throw new InvalidDataException("Unbounded source read.");
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 8099)], cancellationToken);
        }
    }
}
