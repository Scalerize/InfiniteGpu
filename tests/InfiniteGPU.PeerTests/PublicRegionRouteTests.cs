using System.Net;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Peer;
using Xunit;

namespace InfiniteGPU.PeerTests;

// Synthetic literals only. No native peer, socket or DNS resolution is involved.
public sealed class PublicRegionRouteTests
{
    private const string Local = "2a01:1234:abcd:f001::42";
    private const string Remote = "2600:abcd:7777:4321::21";
    private static PublicRegionRoute Route() => new(IPAddress.Parse(Local));

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.1")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("::ffff:10.1.1.1")]
    [InlineData("fe80::a")]
    [InlineData("fd00::15")]
    [InlineData("ff0e::f")]
    [InlineData("64:ff9b::1")]
    [InlineData("2001::3")]
    [InlineData("2001:db8::1")]
    [InlineData("2001:10::1")]
    [InlineData("2002:ac10::1")]
    [InlineData("3fff:123::1")]
    [InlineData("3ffe::1")]
    [InlineData("2a01:abcd:1::1%12")]
    [InlineData("2a01::200:5efe:c000:201")]
    public void RefuseNonPublicBindingsBeforeNativeLoad(string value)
    {
        var address = IPAddress.Parse(value);
        Assert.False(RegionAnswer.IsPublicIPv6(address));
        Assert.Throws<ArgumentException>(() => new RegionAnswer(address));
    }

    [Fact]
    public void OnlyTheAnnouncedPublicPairCanCarryTheResult()
    {
        var route = Route();
        Assert.Equal(Local, route.BindAddress);
        Assert.True(RegionAnswer.IsPublicIPv6(IPAddress.Parse(Remote)));
        var offer = route.FilterOffer(Sdp(Remote));
        var answer = route.FilterAnswer(Sdp(Local));
        foreach (var (value, address) in new[] { (offer, Remote), (answer, Local) })
        {
            Assert.True(DirectPacket.ValidRegionDescription(value));
            Assert.DoesNotContain("127.0.0.1", value);
            Assert.DoesNotContain("192.168.", value);
            Assert.DoesNotContain("fd00:", value);
            Assert.DoesNotContain("fe80:", value);
            Assert.DoesNotContain("4500", value);
            Assert.Contains($"o=rtc 42 0 IN IP6 {address}\r\n", value);
            Assert.Contains($"m=application 4800 UDP/DTLS/SCTP webrtc-datachannel\r\nc=IN IP6 {address}\r\n", value);
            Assert.Contains($"a=candidate:4 1 UDP 1234 {address} 4800 typ host", value);
        }
        Assert.True(route.Matches(Local + ":4800", Remote + ":4800"));
        Assert.True(route.Matches($"[{Local}]:4800", $"[{Remote}]:4800"));
        Assert.False(route.Matches(null, Remote + ":4800"));
        Assert.False(route.Matches(Local + ":4800", "192.168.1.1:4500"));
        Assert.False(route.Matches(Local + ":4800", Remote + ":4801"));
        Assert.False(route.Matches(Local + ":4801", Remote + ":4800"));
        Assert.False(route.Matches(Remote + ":4800", Local + ":4800"));
        Assert.False(route.Matches(Local + ":4800", Remote + ":4800\n"));
        Assert.Throws<InvalidDataException>(() => route.FilterOffer(Sdp(Remote)));
        Assert.Throws<InvalidDataException>(() => route.FilterAnswer(Sdp(Local)));
    }

    [Fact]
    public void DoNotContactTheLocalLinkOrAdvertiseAnotherAdapter()
    {
        Assert.Throws<InvalidDataException>(() => Route().FilterOffer(Sdp("192.168.1.33")));
        Assert.Throws<InvalidDataException>(() => Route().FilterOffer(Sdp("2a01:1234:abcd:f001::23")));
        var route = Route();
        route.FilterOffer(Sdp(Remote));
        Assert.Throws<InvalidDataException>(() => route.FilterAnswer(Sdp("2a01:1234:abcd:f002::42")));
        Assert.False(route.Matches(Local + ":4800", Remote + ":4800"));
    }

    [Theory]
    [InlineData("a=candidate:4", "a=Candidate:4")]
    [InlineData("a=candidate:4", " a=candidate:4")]
    [InlineData("a=candidate:4", "a=candidate:4\ra=candidate:4")]
    [InlineData("a=candidate:4", "a=candidate:4\na=candidate:4")]
    [InlineData("UDP 1234", "UDP  1234")]
    [InlineData("UDP 1234", "UDP 01234")]
    [InlineData("4800 typ", "04800 typ")]
    [InlineData("4800 typ", "80 typ")]
    [InlineData("4800 typ host", "4800 typ host raddr 10.1.2.3 rport 1234")]
    [InlineData("a=mid:0", "a=remote-candidates:1 192.168.1.2 4567")]
    [InlineData("a=mid:0", "a=ice-lite")]
    [InlineData(Remote, "2600:abcd:7777:4321:0:0:0:21")]
    [InlineData(Remote, "2600:abcd:7777:4321::21%8")]
    [InlineData(Remote, "peer.invalid")]
    [InlineData("IP4 192.168.1.1", "IP6 192.168.1.1")]
    public void NonCanonicalOrUnrecognizedSignalingCannotReachIce(string before, string after) =>
        Assert.Throws<InvalidDataException>(() => Route().FilterOffer(Sdp(Remote).Replace(before, after)));

    private static string Sdp(string candidate) => string.Join("\r\n",
        "v=0", "o=rtc 42 0 IN IP4 127.0.0.1", "s=-", "t=0 0", "a=group:BUNDLE 0",
        "a=msid-semantic:WMS *", "a=ice-options:trickle",
        "a=fingerprint:sha-256 " + string.Join(":", Enumerable.Repeat("00", 32)),
        "m=application 4500 UDP/DTLS/SCTP webrtc-datachannel", "c=IN IP4 192.168.1.1",
        "a=mid:0", "a=sendrecv", "a=sctp-port:5000", "a=max-message-size:65536",
        "a=setup:actpass", "a=ice-ufrag:stub", "a=ice-pwd:synthetic",
        "a=candidate:1 1 UDP 1234 192.168.1.1 4500 typ host",
        "a=candidate:2 1 UDP 1234 fd00::3 4600 typ host",
        "a=candidate:3 1 UDP 1234 fe80::42 4700 typ host",
        $"a=candidate:4 1 UDP 1234 {candidate} 4800 typ host",
        "a=end-of-candidates", "");
}
