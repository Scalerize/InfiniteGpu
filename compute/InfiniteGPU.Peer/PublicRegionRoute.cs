using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using InfiniteGPU.Compute.Transport;

[assembly: InternalsVisibleTo("InfiniteGPU.PeerTests")]

namespace InfiniteGPU.Peer;

/// <summary>One non-trickled libdatachannel exchange, restricted before ICE sees any endpoints.</summary>
internal sealed class PublicRegionRoute
{
    private readonly IPAddress _local;
    private readonly IPNetwork _localLink;
    private HashSet<IPEndPoint>? _offered;
    private HashSet<IPEndPoint>? _answered;
    internal string BindAddress => _local.ToString();

    internal PublicRegionRoute(IPAddress local)
    {
        if (!IsPublic(local)) throw new ArgumentException("Expected public IPv6.", nameof(local));
        var bytes = local.GetAddressBytes();
        _local = new IPAddress(bytes);
        bytes.AsSpan(8).Clear();
        _localLink = new IPNetwork(new IPAddress(bytes), 64);
    }

    // Only regional Internet registry assignments. Fail closed for reserved ranges,
    // transition mechanisms, special-purpose and documentation prefixes.
    // https://www.iana.org/assignments/ipv6-unicast-address-assignments/
    internal static bool IsPublic(IPAddress? address)
    {
        if (address is not { AddressFamily: AddressFamily.InterNetworkV6, ScopeId: 0 }) return false;
        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out _) ||
            bytes[8] is 0 or 2 && bytes[9] == 0 && bytes[10] == 0x5e && bytes[11] == 0xfe) return false;
        int prefix = bytes[0] << 8 | bytes[1], next = bytes[2] << 8 | bytes[3];
        return prefix switch
        {
            0x2001 => next is >= 0x0200 and <= 0x0fff and not 0x0db8 or
                >= 0x1200 and <= 0x4dff or >= 0x5000 and <= 0x5fff or >= 0x8000 and <= 0xbfff,
            0x2003 => next < 0x4000,
            >= 0x2400 and <= 0x241f or >= 0x2600 and <= 0x260f or >= 0x2630 and <= 0x263f or
            >= 0x2800 and <= 0x280f or >= 0x2a00 and <= 0x2a1f or >= 0x2c00 and <= 0x2c0f => true,
            0x2610 or 0x2620 => next < 0x0200,
            _ => false
        };
    }

    internal string FilterOffer(string sdp)
    {
        if (_offered != null) throw Rejected();
        var result = Filter(sdp, false, out var peers);
        _offered = peers;
        return result;
    }

    internal string FilterAnswer(string sdp)
    {
        if (_offered == null || _answered != null) throw Rejected();
        var result = Filter(sdp, true, out var peers);
        _answered = peers;
        return result;
    }

    internal bool Matches(string? local, string? remote) =>
        _answered != null && _offered != null && Matches(local, _answered) && Matches(remote, _offered);

    private static bool Matches(string? selected, HashSet<IPEndPoint> endpoints)
    {
        // libjuice emits an unbracketed numeric host followed by ':' and a decimal
        // port. Compare whole endpoints instead of parsing the final IPv6 component.
        foreach (var endpoint in endpoints)
            if (selected == endpoint.ToString() ||
                selected == string.Create(CultureInfo.InvariantCulture, $"{endpoint.Address}:{endpoint.Port}"))
                return true;
        return false;
    }

    private string Filter(string sdp, bool answer, out HashSet<IPEndPoint> endpoints)
    {
        if (!DirectPacket.ValidRegionDescription(sdp) || !sdp.EndsWith("\r\n", StringComparison.Ordinal))
            throw Rejected();
        var lines = sdp[..^2].Split("\r\n");
        if (lines.Length is < 7 or > 48 || lines[0] != "v=0" || lines[2] != "s=-" || lines[3] != "t=0 0")
            throw Rejected();
        var origin = lines[1].Split(' ');
        if (origin is not ["o=rtc" or "o=-", _, "0", "IN", "IP4" or "IP6", _] ||
            !ulong.TryParse(origin[1], NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
            !Canonical(origin[4], origin[5])) throw Rejected();

        endpoints = [];
        var output = new List<string>(lines.Length) { lines[0], "", lines[2], lines[3] };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int media = -1, connection = -1;
        IPEndPoint? first = null;
        foreach (string line in lines.AsSpan(4))
        {
            if (line.Length == 0 || line.Contains('\r') || line.Contains('\n')) throw Rejected();
            if (line.StartsWith("a=candidate:", StringComparison.Ordinal))
            {
                if (connection < 0 || seen.Contains("a=end-of-candidates")) throw Rejected();
                var candidate = Candidate(line);
                if (!IsPublic(candidate.Address) ||
                    (answer ? !_local.Equals(candidate.Address) : _localLink.Contains(candidate.Address))) continue;
                first ??= candidate;
                if (endpoints.Add(candidate)) output.Add(line);
                continue;
            }

            var key = line.Split(':', 2)[0];
            if (!seen.Add(key)) throw Rejected();
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                if (media >= 0 || line.Split(' ') is not ["m=application", var port, "UDP/DTLS/SCTP", "webrtc-datachannel"]
                    || port != "9" && !Port(port, out _)) throw Rejected();
                media = output.Count;
            }
            else if (line.StartsWith("c=", StringComparison.Ordinal))
            {
                if (media < 0 || connection >= 0 || line.Split(' ') is not ["c=IN", var family, var ip] ||
                    !Canonical(family, ip)) throw Rejected();
                connection = output.Count;
            }
            else if (!Attribute(key, line)) throw Rejected();
            output.Add(line);
        }
        if (first == null || media < 0 || connection < 0 ||
            !seen.Contains("a=ice-pwd") || !seen.Contains("a=ice-ufrag")) throw Rejected();
        // The default candidate may be private even when a usable public host was
        // advertised later. Never echo a stale endpoint in any of the SDP headers.
        output[1] = $"{origin[0]} {origin[1]} 0 IN IP6 {first.Address}";
        output[media] = string.Create(CultureInfo.InvariantCulture,
            $"m=application {first.Port} UDP/DTLS/SCTP webrtc-datachannel");
        output[connection] = $"c=IN IP6 {first.Address}";
        var result = string.Join("\r\n", output) + "\r\n";
        return DirectPacket.ValidRegionDescription(result) ? result : throw Rejected();
    }

    private static bool Canonical(string family, string host) =>
        IPAddress.TryParse(host, out var ip) && family == (ip.AddressFamily == AddressFamily.InterNetwork ? "IP4" : "IP6")
        && !host.Contains('%') && host == ip.ToString();

    private static IPEndPoint Candidate(string line)
    {
        var fields = line["a=candidate:".Length..].Split(' ');
        if (fields is not [_, "1", "UDP" or "udp", _, _, _, "typ", "host"] ||
            !Number(fields[0]) || !Number(fields[3]) || !IPAddress.TryParse(fields[4], out var ip) ||
            fields[4].Contains('%') || fields[4] != ip.ToString() || !Port(fields[5], out int port)) throw Rejected();
        return new(ip, port);
    }

    private static bool Attribute(string key, string line)
    {
        if (line is "a=sendrecv" or "a=end-of-candidates" or "a=msid-semantic:WMS *" or
            "a=setup:active" or "a=setup:passive" or "a=setup:actpass" or "a=group:BUNDLE 0" or "a=mid:0" or
            "a=ice-options:trickle" or "a=ice-options:ice2" or
            "a=ice-options:ice2 trickle" or "a=ice-options:trickle ice2") return true;
        if (line.Length <= key.Length + 1) return false;
        string value = line[(key.Length + 1)..];
        return key switch
        {
            "a=fingerprint" => true, // DirectPacket has validated the single SHA-256 fingerprint.
            "a=sctp-port" => Port(value, out _),
            "a=max-message-size" => Number(value),
            "a=ice-ufrag" or "a=ice-pwd" => value.Length <= 256 &&
                value.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '-' or '_'),
            _ => false
        };
    }

    private static bool Number(string value) => uint.TryParse(value, NumberStyles.None,
        CultureInfo.InvariantCulture, out uint number) && number > 0 && value[0] != '0';

    private static bool Port(string value, out int port) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
        port is >= 1024 and <= 65535 && value[0] != '0';

    private static InvalidDataException Rejected() => new("No permitted public IPv6 route.");
}
