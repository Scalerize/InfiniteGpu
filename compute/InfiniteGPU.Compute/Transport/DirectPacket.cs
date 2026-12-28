using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace InfiniteGPU.Compute.Transport;

/// <summary>Bounded signaling and result frames for ordered WebRTC data channels.</summary>
public static class DirectPacket
{
    public const string Open = "OpenRegionOutput";
    public const string Wait = "WaitRegionOutput";
    public const string Claim = "ClaimRegionOutput";
    public const string Answer = "AnswerRegionOutput";
    public const string Label = "infinitegpu-stage-v1";
    public const int Block = 64 * 1024;
    public const int MaximumRegionBytes = (32 << 20) + (128 * 192);

    public static bool ValidDescription(string? sdp)
    {
        if (sdp is not { Length: >= 20 and <= 32768 } || !sdp.StartsWith("v=0", StringComparison.Ordinal) ||
            !sdp.Contains("a=fingerprint:sha-256 ", StringComparison.OrdinalIgnoreCase)) return false;
        int media = 0;
        foreach (var line in sdp.AsSpan().EnumerateLines())
        {
            if (line.Length > 1024) return false;
            if (line.StartsWith("m="))
            {
                if (!line.StartsWith("m=application ") || !line.Contains("UDP/DTLS/SCTP", StringComparison.Ordinal))
                    return false;
                media++;
            }
        }
        return media == 1;
    }

    // Region transfers do not use external relays, network names or trickled candidates.
    public static bool ValidRegionDescription(string? sdp)
    {
        if (!ValidDescription(sdp) || sdp!.Length > 12 * 1024 || sdp.Any(c => c is not ('\r' or '\n') && (c < 32 || c > 126)))
            return false;
        int candidates = 0, fingerprints = 0;
        foreach (var line in sdp.Split('\n', StringSplitOptions.TrimEntries))
        {
            // A bare CR embedded in a line must not hide an extra candidate from the policy parser.
            if (line.Contains('\r')) return false;
            if (line.StartsWith("a=fingerprint:", StringComparison.OrdinalIgnoreCase))
            {
                const string prefix = "a=fingerprint:sha-256 ";
                if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || line.Length != prefix.Length + 95)
                    return false;
                var fingerprint = line.AsSpan(prefix.Length);
                for (int i = 0; i < fingerprint.Length; i++)
                    if (i % 3 == 2 ? fingerprint[i] != ':' : !char.IsAsciiHexDigit(fingerprint[i])) return false;
                ++fingerprints;
            }
            const string candidate = "a=candidate:";
            if (!line.StartsWith(candidate, StringComparison.OrdinalIgnoreCase)) continue;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // libjuice parses a foundation of at most 32 ICE characters and an unsigned
            // decimal priority. A longer first token can otherwise shift subsequent fields.
            var foundation = parts[0].AsSpan(candidate.Length);
            if (++candidates > 16 || parts.Length < 8 || foundation.Length is 0 or > 32 ||
                foundation.ContainsAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+/") ||
                parts[1] != "1" ||
                !parts[2].Equals("udp", StringComparison.OrdinalIgnoreCase) || parts[6] != "typ" || parts[7] != "host" ||
                parts[3].Length > 10 || !uint.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var priority) ||
                priority == 0 || !Host(parts[4]) || parts[5].Length > 32 ||
                !ushort.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port < 1024)
                return false;
        }
        return candidates > 0 && fingerprints == 1;
    }

    private static bool Host(string value)
    {
        if (!IPAddress.TryParse(value, out var address)) return false;
        // IPAddress also accepts legacy decimal, hexadecimal and octal IPv4, plus
        // bracketed or scoped IPv6. ICE host addresses must not rely on local parsing conventions.
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return address.GetAddressBytes()[0] is > 0 and < 224 && value == address.ToString();
        return !address.IsIPv4MappedToIPv6 && !address.IsIPv6Multicast && !address.Equals(IPAddress.IPv6Any) &&
            value.All(c => char.IsAsciiHexDigit(c) || c == ':');
    }
}
