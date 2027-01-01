using InfiniteGPU.Tools;
using System.Net;
using System.Text.Json;

namespace InfiniteGPU.ClientBridge;

/// <summary>OAuth device authorization (RFC 8628) for pre-registered public clients.
/// No client secret, refresh token, browser callback or WebView navigation.</summary>
internal sealed record OAuthGrant(string Token, DateTimeOffset Expires, string ClientId, Uri? Revocation)
{
    public override string ToString() => nameof(OAuthGrant);

    internal static async Task<OAuthGrant> ConnectAsync(Uri resource, IToolVault vault, CancellationToken ct)
    {
        static Uri AtOrigin(Uri issuer, string value)
        {
            var uri = PublicHttp.Validate(new Uri(value, UriKind.Absolute));
            if (uri.IdnHost != issuer.IdnHost || uri.Query.Length != 0) throw new ToolException("Issuer origin mismatch.");
            return uri;
        }

        string path = resource.AbsolutePath.TrimEnd('/');
        var info = await MetadataAsync(resource, ["/.well-known/oauth-protected-resource" + path,
            "/.well-known/oauth-protected-resource"], ct).ConfigureAwait(false);
        if (info.GetProperty("resource").GetString() != resource.AbsoluteUri ||
            info.GetProperty("authorization_servers") is not { ValueKind: JsonValueKind.Array } issuers ||
            issuers.GetArrayLength() != 1)
            throw new ToolException("Cannot verify the authorization service.");
        var issuer = PublicHttp.Validate(new Uri(issuers[0].GetString()!, UriKind.Absolute));
        if (issuer.Query.Length > 0) throw new ToolException("Invalid issuer.");
        string suffix = issuer.AbsolutePath.TrimEnd('/');
        var meta = await MetadataAsync(issuer, ["/.well-known/oauth-authorization-server" + suffix,
            "/.well-known/openid-configuration" + suffix, suffix + "/.well-known/openid-configuration"], ct).ConfigureAwait(false);
        if (meta.GetProperty("issuer").GetString() != issuer.OriginalString)
            throw new ToolException("Issuer mismatch.");
        var device = AtOrigin(issuer, meta.GetProperty("device_authorization_endpoint").GetString()!);
        var token = AtOrigin(issuer, meta.GetProperty("token_endpoint").GetString()!);
        var revocation = meta.TryGetProperty("revocation_endpoint", out var revoke) ? AtOrigin(issuer, revoke.GetString()!) : null;
        string client = await vault.PromptAsync("Connect with OAuth",
            $"Enter the public client ID registered with {issuer.IdnHost} for {resource.AbsoluteUri}. Do not enter a password or key.",
            false, ct).ConfigureAwait(false) ?? throw new OperationCanceledException();
        _ = SearchCredential.CheckKey(client);
        using var authorization = await PublicHttp.Client.PostAsync(device,
            new FormUrlEncodedContent([new("client_id", client), new("resource", resource.AbsoluteUri)]), ct).ConfigureAwait(false);
        PublicHttp.RequireSuccess(authorization);
        var challenge = await ReadAsync(authorization, ct).ConfigureAwait(false);
        var verification = AtOrigin(issuer, challenge.GetProperty("verification_uri").GetString()!);
        string code = challenge.GetProperty("user_code").GetString()!;
        if (code.Length is 0 or > 32 || code.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new ToolException("Invalid device code.");
        int interval = challenge.TryGetProperty("interval", out var seconds) ? Math.Clamp(seconds.GetInt32(), 1, 120) : 5;
        var expires = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(challenge.GetProperty("expires_in").GetInt32(), 0, 100));
        string? confirmation = await vault.PromptAsync("Verify this device",
            $"On another device, open {verification.AbsoluteUri} and enter {code}. After authorizing access to {resource.IdnHost}, enter the same code here.",
            false, ct).ConfigureAwait(false);
        if (confirmation != code) throw new OperationCanceledException();

        while (DateTimeOffset.UtcNow < expires)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct).ConfigureAwait(false);
            using var response = await PublicHttp.Client.PostAsync(token, new FormUrlEncodedContent([
                new("client_id", client), new("device_code", challenge.GetProperty("device_code").GetString()!),
                new("grant_type", "urn:ietf:params:oauth:grant-type:device_code"), new("resource", resource.AbsoluteUri)
            ]), ct).ConfigureAwait(false);
            var result = await ReadAsync(response, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.BadRequest && result.TryGetProperty("error", out var error))
            {
                if (error.GetString() == "authorization_pending") continue;
                if (error.GetString() == "slow_down") { interval += 5; continue; }
            }
            PublicHttp.RequireSuccess(response);
            if (!string.Equals(result.GetProperty("token_type").GetString(), "Bearer", StringComparison.OrdinalIgnoreCase))
                throw new ToolException("Unsupported token type.");
            var value = SearchCredential.CheckKey(result.GetProperty("access_token").GetString()!);
            int lifetime = result.GetProperty("expires_in").GetInt32();
            if (lifetime <= 0) break;
            return new OAuthGrant(value, DateTimeOffset.UtcNow.AddSeconds(Math.Min(lifetime, 86400)), client, revocation);
        }
        throw new ToolException("Authorization expired.");
    }

    private static async Task<JsonElement> MetadataAsync(Uri origin, string[] paths, CancellationToken ct)
    {
        foreach (var path in paths.Distinct())
        {
            var address = PublicHttp.Validate(new Uri(origin, path));
            if (address.IdnHost != origin.IdnHost) throw new ToolException("Unexpected issuer origin.");
            using var response = await PublicHttp.Client.GetAsync(address, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) continue;
            PublicHttp.RequireSuccess(response);
            return await ReadAsync(response, ct).ConfigureAwait(false);
        }
        throw new ToolException("OAuth device authorization is unavailable.");
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, CancellationToken ct) =>
        JsonElement.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false),
            new() { AllowDuplicateProperties = false, MaxDepth = 16 });

    internal async Task RevokeAsync(CancellationToken ct)
    {
        if (Revocation == null || Expires <= DateTimeOffset.UtcNow) return;
        try
        {
            using var response = await PublicHttp.Client.PostAsync(PublicHttp.Validate(Revocation),
                new FormUrlEncodedContent([new("token", Token), new("client_id", ClientId)]), ct).ConfigureAwait(false);
        }
        catch (HttpRequestException) { } // Local disconnection must work offline.
    }
}
