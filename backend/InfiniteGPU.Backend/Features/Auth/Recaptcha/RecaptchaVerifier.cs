using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Auth.Recaptcha;

internal sealed class RecaptchaVerifier(IOptions<RecaptchaOptions> settings, IHttpClientFactory clients,
    TimeProvider clock) : IDisposable
{
    internal const string Client = "Recaptcha.Verify";
    private const string Verify = "https://www.google.com/recaptcha/api/siteverify";
    internal const string Header = "X-InfiniteGPU-Recaptcha";
    private const int MaximumResponseBytes = 16 * 1024;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 8 };
    private readonly RecaptchaOptions _options = settings.Value;
    // Google enforces single use across instances. Keep a second bounded check for racing local
    // requests, using only digests of accepted tokens, never requests, accounts or credentials.
    private readonly MemoryCache _used = new(new MemoryCacheOptions { SizeLimit = 4096 });
    private readonly Lock _gate = new();

    private sealed record Verification(
        [property: JsonPropertyName("success")] bool Success,
        [property: JsonPropertyName("score")] double? Score,
        [property: JsonPropertyName("hostname")] string? Host,
        [property: JsonPropertyName("action")] string? Action,
        [property: JsonPropertyName("challenge_ts")] DateTimeOffset? Issued,
        [property: JsonPropertyName("error-codes")] string[]? Errors,
        [property: JsonPropertyName("error-message")] string? ErrorMessage,
        [property: JsonPropertyName("error")] string? Error);

    internal async Task<RecaptchaDecision> VerifyAsync(string? token, RecaptchaAction action, CancellationToken ct)
    {
        if (token is not { Length: > 0 and <= 8192 } ||
            token.Any(c => c is < '!' or > '~' or ',')) return RecaptchaDecision.Reject;
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
        if (_used.TryGetValue(digest, out _)) return RecaptchaDecision.Reject;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        try
        {
            using var client = clients.CreateClient(Client);
            using var message = new HttpRequestMessage(HttpMethod.Post, Verify)
            {
                Content = new FormUrlEncodedContent([
                    new("secret", _options.SecretKey!), new("response", token)
                ])
            };
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentLength > MaximumResponseBytes ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                return RecaptchaDecision.Unavailable;
            await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, limit.Token);
            var bytes = await response.Content.ReadAsByteArrayAsync(limit.Token);
            var result = JsonSerializer.Deserialize<Verification>(bytes, Strict);
            if (result == null) return RecaptchaDecision.Unavailable;
            if (result.Errors is { Length: > 0 } || !string.IsNullOrEmpty(result.ErrorMessage) ||
                !string.IsNullOrEmpty(result.Error))
            {
                // In particular, never accept a synthetic high score with an over-quota error.
                return result.Errors is ["timeout-or-duplicate"] or ["invalid-input-response"] or ["missing-input-response"]
                    ? RecaptchaDecision.Reject : RecaptchaDecision.Unavailable;
            }
            var now = clock.GetUtcNow();
            var expected = action == RecaptchaAction.Login ? "login" : "register";
            if (!result.Success || result.Action != expected || result.Score is not (>= 0 and <= 1) ||
                result.Score < _options.MinimumScore ||
                !string.Equals(result.Host, _options.Hostname, StringComparison.OrdinalIgnoreCase) ||
                result.Issued is not { } issued || issued > now || now - issued >= Lifetime)
                return RecaptchaDecision.Reject;
            limit.Token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_used.TryGetValue(digest, out _)) return RecaptchaDecision.Reject;
                _used.Set(digest, true, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = Lifetime });
            }
            return RecaptchaDecision.Allow;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return RecaptchaDecision.Unavailable; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            return RecaptchaDecision.Unavailable;
        }
    }

    public void Dispose() => _used.Dispose();
}
