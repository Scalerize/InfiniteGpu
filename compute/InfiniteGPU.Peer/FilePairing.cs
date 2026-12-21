using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Peer;

/// <summary>Out-of-band offer/answer for the two-computer experiment. No account, discovery relay or listener.</summary>
public static class FilePairing
{
    private sealed record Exchange(int Protocol, Guid Session, DateTimeOffset Expires, bool Response, string Description,
        DateTimeOffset? ConnectAt = null);
    private const int Version = 1;
    public const string Invitation = "Invitation.igpu";
    private const int MaxBytes = 65536;

    public static async Task<IMessageChannel> OpenAsync(string directory, bool lead, bool local,
        string[] stun, int maximum, TimeSpan wait, TimeSpan idle, int delay, CancellationToken ct)
    {
        if (stun.Length > 2 || stun.Any(value => value != "stun:stun.cloudflare.com:3478"))
            throw new InvalidDataException("Unexpected discovery service.");
        var file = Path.Combine(directory, Invitation);
        var until = DateTimeOffset.UtcNow + wait;
        var invitation = lead ? new Exchange(Version, Guid.NewGuid(), until, false, "")
            : await ReadAsync(file, null, until, ct);
        var answer = Path.Combine(directory, $"Reponse-{invitation.Session:N}.igpu");
        var timeout = TimeSpan.FromSeconds(15);
        var peer = new DirectNegotiation.Connection(local ? [] : stun, maximum, idle);
        try
        {
            if (lead)
            {
                string offer = await peer.OfferAsync(timeout, ct, manual: true);
                Publish(file, invitation with { Description = offer });
                Console.WriteLine($"Invitation prete. Envoyez {file} au PC 2.");
                Console.WriteLine($"Deposez sa reponse dans ce dossier avant {until.LocalDateTime:HH:mm:ss}.");
                Console.WriteLine($"Fichier attendu : {Path.GetFileName(answer)}");
                var reply = await ReadAsync(answer, invitation, until, ct);
                await RendezvousAsync(reply, ct);
                peer.Accept(reply.Description);
            }
            else
            {
                // Both peers gather their own ICE candidates while idle. At the agreed instant libdatachannel
                // rolls back this local offer and answers with the same ICE credentials, certificate and SCTP stream.
                var preflight = await peer.OfferAsync(timeout, ct, manual: true);
                var response = preflight.Replace("a=setup:actpass", "a=setup:active", StringComparison.Ordinal);
                var reply = invitation with { Description = response, Response = true, ConnectAt = DateTimeOffset.UtcNow.AddSeconds(delay) };
                if (reply.ConnectAt >= reply.Expires) throw new TimeoutException("Invitation about to expire.");
                Publish(answer, reply);
                Console.WriteLine($"Reponse prete. Transmettez ce fichier maintenant au PC 1 :\n{answer}");
                Console.WriteLine("Gardez cette fenetre ouverte.");
                await RendezvousAsync(reply, ct);
                var actual = await peer.AnswerAsync(invitation.Description, timeout, ct);
                foreach (var line in actual.AsSpan().EnumerateLines())
                    if ((line.StartsWith("a=fingerprint:") || line.StartsWith("a=ice-ufrag:") ||
                        line.StartsWith("a=ice-pwd:") || line.StartsWith("a=setup:")) &&
                        !response.AsSpan().Contains(line, StringComparison.Ordinal))
                        throw new InvalidDataException("The generated answer changed during negotiation.");
            }
            var connection = await peer.OpenAsync(TimeSpan.FromSeconds(45), ct);
            Console.WriteLine("Liaison WebRTC etablie.");
            return connection;
        }
        catch { peer.Dispose(); throw; }
    }

    private static async Task RendezvousAsync(Exchange reply, CancellationToken ct)
    {
        var start = reply.ConnectAt ?? throw new InvalidDataException("Missing meeting time.");
        var delay = start - DateTimeOffset.UtcNow;
        if (start >= reply.Expires || delay.TotalSeconds is > 300 or < -15) throw new TimeoutException("Meeting missed.");
        if (delay <= TimeSpan.Zero) return;
        Console.WriteLine($"Connexion automatique a {start.LocalDateTime:HH:mm:ss} (heure locale).");
        await Task.Delay(delay, ct);
    }

    private static void Publish(string path, Exchange value)
    {
        if (!DirectNegotiation.Valid(value.Description)) throw new InvalidDataException("Invalid local SDP.");
        bool hasReflexive = value.Description.Contains(" typ srflx ", StringComparison.OrdinalIgnoreCase);
        Console.WriteLine($"Candidat public STUN : {(hasReflexive ? "oui" : "non ou IP directement accessible")}.");
        using var buffer = new MemoryStream(2048);
        JsonSerializer.Serialize(buffer, value);
        if (buffer.Length > MaxBytes) throw new InvalidDataException("Description too large.");
        var partial = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
            File.Move(partial, path, false);
        }
        finally { File.Delete(partial); }
    }

    private static async Task<Exchange> ReadAsync(string path, Exchange? invite, DateTimeOffset deadline, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var wait = deadline - DateTimeOffset.UtcNow;
        var bytes = GC.AllocateUninitializedArray<byte>(MaxBytes);
        while (clock.Elapsed < wait)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(path))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Connection file must be a local regular file.");
                try
                {
                    await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (stream.Length is < 1 or > MaxBytes) throw new InvalidDataException("Unexpected file size.");
                    int length = (int)stream.Length;
                    await stream.ReadExactlyAsync(bytes.AsMemory(0, length), ct);
                    var value = JsonSerializer.Deserialize<Exchange>(bytes.AsSpan(0, length));
                    if (value is not { Protocol: Version } || value.Session == Guid.Empty ||
                        value.Response != (invite != null) || value.Expires < DateTimeOffset.UtcNow ||
                        value.Expires > DateTimeOffset.UtcNow.AddMinutes(31) || !DirectNegotiation.Valid(value.Description) ||
                        invite != null && (value.Expires != invite.Expires || value.Session != invite.Session))
                        throw new InvalidDataException("Expired or unrelated connection file.");
                    return value;
                }
                catch (IOException) when (clock.Elapsed < wait) { }
                catch (JsonException)
                {
                    throw new InvalidDataException("Invalid connection file.");
                }
            }
            await Task.Delay(350, ct);
        }
        throw new TimeoutException("Connection file missing.");
    }
}
