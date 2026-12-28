using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace InfiniteGPU.ClientBridge;

public interface ISessionVerifier
{
    Task<string?> AccountAsync(string token, CancellationToken ct);
}

/// <summary>Obtains the authenticated account from the API, independent of the display profile sent by React.</summary>
public sealed class SessionVerifier : ISessionVerifier, IDisposable
{
    private readonly HttpClient _client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 4096
    };
    private readonly Uri _endpoint;
    private readonly Lock _gate = new();
    private SharingObserver? _sharing;
    public VerifiedIdentity? LastVerified { get; private set; }
    public long? LastCheckStarted { get; private set; }

    public SessionVerifier(Uri apiOrigin, bool allowLoopbackDevelopment = false)
    {
        _ = new BridgeOrigin(apiOrigin, allowLoopbackDevelopment);
        _endpoint = new Uri(apiOrigin, "/api/auth/session");
    }

    public async Task<string?> AccountAsync(string token, CancellationToken ct)
    {
        SharingObserver? observer;
        lock (_gate) observer = _sharing;
        long start = TimeProvider.System.GetTimestamp();
        var identity = await VerifyAsync(token, ct).ConfigureAwait(false);
        lock (_gate)
        {
            // A navigation can finish checking an old session after a new one has
            // attached, even if it uses the same account and token.
            if (observer != _sharing) return identity?.Account;
            LastVerified = identity;
            LastCheckStarted = start;
        }
        if (identity is { PhoneSharingEnabled: false }) observer?.Disable(identity.Account, token);
        return identity?.Account;
    }

    /// <summary>Observe refusals on account rechecks. A successful recheck never starts sharing.</summary>
    public IDisposable ObservePhoneSharingVeto(string account, string token, Action disable)
    {
        ArgumentException.ThrowIfNullOrEmpty(account);
        ArgumentException.ThrowIfNullOrEmpty(token);
        ArgumentNullException.ThrowIfNull(disable);
        lock (_gate)
        {
            if (_sharing != null) throw new InvalidOperationException("A phone sharing guard is already attached.");
            return _sharing = new SharingObserver(this, account, token, disable);
        }
    }

    private sealed class SharingObserver(SessionVerifier owner, string account, string token, Action disable) : IDisposable
    {
        internal void Disable(string verifiedAccount, string verifiedToken)
        {
            if (account == verifiedAccount && token == verifiedToken) disable();
        }

        public void Dispose()
        {
            lock (owner._gate)
                if (owner._sharing == this) owner._sharing = null;
        }
    }

    public async Task<VerifiedIdentity?> VerifyAsync(string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await _client.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return null;
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri != _endpoint) throw new InvalidDataException("Incorrect session origin.");
        return await response.Content.ReadFromJsonAsync(BridgeWireJson.Default.VerifiedIdentity, ct)
            .ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_gate) _sharing = null;
        _client.Dispose();
    }
}
