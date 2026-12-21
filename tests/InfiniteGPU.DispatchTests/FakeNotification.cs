using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace InfiniteGPU.DispatchTests;

internal static class FakeNotification
{
    // Random test-only signing secrets. They are never printed, persisted or sent outside the loopback host.
    internal static readonly string Platform = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    internal static readonly string Connected = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public static async Task<HttpStatusCode> SendAsync(HttpClient client, string type, object resource,
        CancellationToken ct, string? account = null, bool live = false, bool tamper = false, string? secret = null,
        long offsetSeconds = 0, Guid? eventId = null)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + offsetSeconds;
        var payload = JsonSerializer.Serialize(new
        {
            id = $"evt_{(eventId ?? Guid.NewGuid()):N}", type, account, livemode = live, data = new { @object = resource }
        });
        var key = secret ?? (account == null ? Platform : Connected);
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes($"{timestamp}.{payload}"));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/stripe")
        {
            Content = new StringContent(tamper ? payload + " " : payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Stripe-Signature", $"t={timestamp},v1={Convert.ToHexString(signature).ToLowerInvariant()}");
        using var reply = await client.SendAsync(request, ct);
        return reply.StatusCode;
    }
}
