using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Peer;
using Xunit;

namespace InfiniteGPU.PeerTests;

public sealed class RegionPeerTests
{
    private sealed class PausedClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(2, 6)]
    [InlineData(6, 2)]
    [InlineData(6, 6)]
    public void DirectWindowExpiresAtEarlierDeadlineEvenWithTimersPaused(int duration, int lease)
    {
        var clock = new PausedClock();
        var window = new DirectWindow(() => true, default, TimeSpan.FromSeconds(duration),
            clock.Now.AddSeconds(lease), clock);
        clock.Now = clock.Now.AddSeconds(Math.Min(duration, lease)).AddTicks(-1);
        Assert.True(window.IsOpen());
        clock.Now = clock.Now.AddTicks(1);
        Assert.False(window.IsOpen());
        clock.Now = DateTimeOffset.UnixEpoch;
        Assert.False(window.IsOpen());
    }

    [Fact]
    public void DirectWindowCannotResumeAfterCancellationOrObservedConsentWithdrawal()
    {
        using var session = new CancellationTokenSource();
        bool consent = true;
        var transfer = new DirectWindow(() => consent, session.Token, TimeSpan.FromSeconds(6));
        Assert.True(transfer.IsOpen());
        consent = false;
        Assert.False(transfer.IsOpen());
        consent = true;
        Assert.False(transfer.IsOpen());
        var next = new DirectWindow(() => consent, session.Token, TimeSpan.FromSeconds(6));
        Assert.True(next.IsOpen());
        session.Cancel();
        Assert.False(next.IsOpen());
    }

    [Fact]
    public void DirectAllocationIncludesAllPortsAndHeaders()
    {
        Assert.False(RegionOutputReader.Accepts([]));
        Assert.False(RegionOutputReader.Accepts([0]));
        Assert.False(RegionOutputReader.Accepts([32, -1]));
        Assert.True(RegionOutputReader.Accepts([DirectPacket.MaximumRegionBytes]));
        Assert.True(RegionOutputReader.Accepts(Enumerable.Repeat(1, 128).ToArray()));
        Assert.False(RegionOutputReader.Accepts(Enumerable.Repeat(1, 129).ToArray()));
        Assert.False(RegionOutputReader.Accepts([int.MaxValue, int.MaxValue]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhoneAndDesktopExchangeOnlyAuthorizedOutputs(bool bounded)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        Assert.True(RegionAnswer.Available);
        var ct = limit.Token;
        using var desktop = new DirectOffer();
        using var phone = new RegionAnswer();
        var offer = await desktop.CreateAsync(ct);
        Assert.True(DirectPacket.ValidRegionDescription(offer), "Invalid native offer.");
        var answer = await phone.AnswerAsync(offer, ct);
        Assert.True(DirectPacket.ValidRegionDescription(answer), "Invalid phone answer.");
        await using var channel = await desktop.OpenAsync(answer, ct);
        await phone.OpenAsync(ct);
        var outputs = new[] { new byte[132], new byte[DirectPacket.Block * 2 + 13], new byte[128] };
        new Random(17).NextBytes(outputs[1]);
        var received = new byte[outputs.Length][];
        int[] limits = bounded
            ? [outputs[0].Length, outputs[1].Length + 123, DirectPacket.Block * 2]
            : outputs.Select(x => x.Length).ToArray();
        var read = RegionOutputReader.ReadAsync(channel, limits, (i, bytes) => received[i] = bytes,
            () => true, ct, bounded ? (slot, prefix) =>
            {
                Assert.True(outputs[slot].AsSpan(0, prefix.Length).SequenceEqual(prefix.Span));
                return outputs[slot].Length;
            } : null);
        foreach (var bytes in outputs) await phone.SendAsync(bytes, ct);
        await phone.FinishAsync(ct);
        await read;
        Assert.Equal(outputs[0], received[0]);
        Assert.Equal(outputs[1], received[1]);
        Assert.Equal(outputs[2], received[2]);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            RegionOutputReader.ReadAsync(channel, [32], (_, _) => Assert.Fail(), () => false, ct));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            RegionOutputReader.ReadAsync(channel, [DirectPacket.MaximumRegionBytes, 1], (_, _) => Assert.Fail(), () => true, ct));
    }

    [Fact]
    public void RejectsNonDataOffersAndExternalRendezvous()
    {
        string model = "v=0\r\nm=application 4500 UDP/DTLS/SCTP webrtc-datachannel\r\n" +
            "a=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("00", 32)) +
            "\r\na=candidate:1 1 udp 2122260223 127.0.0.1 4555 typ host\r\n";
        Assert.True(DirectPacket.ValidRegionDescription(model));
        Assert.False(DirectPacket.ValidRegionDescription(model.Replace("00:00", "xx:yy")));
        Assert.False(DirectPacket.ValidRegionDescription(model.Replace("host", "relay")));
        Assert.False(DirectPacket.ValidRegionDescription(model.Replace("udp", "tcp")));
        Assert.False(DirectPacket.ValidRegionDescription(model.Replace("127.0.0.1", "unknown.invalid")));
        Assert.False(DirectPacket.ValidRegionDescription(model.Replace("4555", "80")));
        Assert.False(DirectPacket.ValidRegionDescription(model + "a=mid:0\ra=candidate:2 1 tcp 1 127.0.0.1 80 typ host\r\n"));
        Assert.False(DirectPacket.ValidRegionDescription(model + "m=audio 9 UDP/TLS/RTP/SAVPF 0\r\n"));
        Assert.True(DirectPacket.ValidRegionDescription(model.Replace("host", "host generation 0 network-id 2")));
        Assert.True(DirectPacket.ValidRegionDescription(model.Replace("127.0.0.1", "192.168.10.8")));
        Assert.True(DirectPacket.ValidRegionDescription(model.Replace("127.0.0.1", "fd00:0000:abcd::1")));
        Assert.True(DirectPacket.ValidRegionDescription(model.Replace("candidate:1", "candidate:A/2+")));
        foreach (var ip in new[] { "0177.0.0.1", "0x7f000001", "127.1", "2130706433", "[::1]", "fe80::1%12" })
            Assert.False(DirectPacket.ValidRegionDescription(model.Replace("127.0.0.1", ip)));
        Assert.False(DirectPacket.ValidRegionDescription(model.Replace("candidate:1", "candidate:" + new string('a', 33))));
        Assert.False(DirectPacket.ValidRegionDescription(model.Replace("4555", "+4555")));
        Assert.False(DirectPacket.ValidRegionDescription(model.Replace("2122260223", "-1")));
        Assert.False(DirectPacket.ValidRegionDescription(model.Replace("2122260223", "4294967296")));
    }
}
