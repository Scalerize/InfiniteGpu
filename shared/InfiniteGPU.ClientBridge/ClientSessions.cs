namespace InfiniteGPU.ClientBridge;

/// <summary>Implemented by the native secure store. No plaintext fallback.</summary>
public interface ISessionVault
{
    Task<ClientSession?> ReadAsync(CancellationToken ct);
    Task WriteAsync(ClientSession session, CancellationToken ct);
    Task ClearAsync(CancellationToken ct);
}

/// <summary>Owns provider connections, temporary files and account-scoped caches.
/// User metadata in the WebView never grants a permission.</summary>
public interface IAccountResources
{
    Task ActivateAsync(string verifiedAccount, string token, CancellationToken accountLifetime, CancellationToken ct);
    Task ReleaseAsync(string verifiedAccount);
}

/// <summary>One coordinator per native host. A document reload neither restarts the provider nor reuses a revision.</summary>
public sealed class ClientSessions(ISessionVault vault, ISessionVerifier verifier, IAccountResources resources)
    : IAsyncDisposable
{
    private readonly SemaphoreSlim _transition = new(1, 1);
    private CancellationTokenSource? _account;
    private ClientSession? _active;
    private BridgeDocument? _document;
    private long _revision;
    private bool _applied;
    private bool _clearing;
    private bool _disposed;

    public async Task<ClientSession?> RestoreAsync(BridgeDocument document, CancellationToken cancellation = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(document.Lifetime, cancellation);
        var ct = lifetime.Token;
        await _transition.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Bind(document, ct);
            if (_clearing) await ReleaseAsync(clearVault: true).ConfigureAwait(false);
            var session = _active ?? await vault.ReadAsync(ct).ConfigureAwait(false);
            if (session == null) return null;
            // A transport failure leaves the protected record intact for a later retry.
            if (!session.IsValid || session.User.Id != await verifier.AccountAsync(session.Token, ct).ConfigureAwait(false))
            {
                await ReleaseAsync(clearVault: true).ConfigureAwait(false);
                return null;
            }
            ct.ThrowIfCancellationRequested();
            if (_active == null) await ActivateAsync(session, ct).ConfigureAwait(false);
            return session;
        }
        finally { _transition.Release(); }
    }

    public async Task<bool> UpdateAsync(BridgeDocument document, SessionUpdate change, CancellationToken cancellation = default)
    {
        var next = change.Validate();

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(document.Lifetime, cancellation);
        var ct = lifetime.Token;
        await _transition.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Bind(document, ct);
            if (change.Revision < _revision) return false;
            if (change.Revision == _revision && _applied) return next == _active;
            // Do not let a delayed sign-in replace a more recent failed change or logout.
            _revision = change.Revision;
            _applied = false;
            bool reuse = !_clearing && next != null && _active?.Token == next.Token && _active.User.Id == next.User.Id;
            if (!reuse) await ReleaseAsync(clearVault: true).ConfigureAwait(false);

            if (next != null)
            {
                if (next.User.Id != await verifier.AccountAsync(next.Token, ct).ConfigureAwait(false))
                {
                    if (reuse) await ReleaseAsync(clearVault: true).ConfigureAwait(false);
                    return false;
                }
                ct.ThrowIfCancellationRequested();
                await vault.WriteAsync(next, ct).ConfigureAwait(false);
                if (reuse) _active = next;
                else await ActivateAsync(next, ct).ConfigureAwait(false);
            }
            _applied = true;
            return true;
        }
        finally { _transition.Release(); }
    }

    // An expired credential or a deleted account may be reported by the provider
    // while no page is attached. Never revoke a newer login on a stale response.
    public async Task RevokeAsync(string rejectedToken)
    {
        await _transition.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_active != null && _active.Token == rejectedToken)
                await ReleaseAsync(clearVault: true).ConfigureAwait(false);
        }
        finally { _transition.Release(); }
    }

    private void Bind(BridgeDocument document, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        if (ReferenceEquals(_document, document)) return;
        if (_document != null && !_document.Lifetime.IsCancellationRequested)
            throw new BridgeException(BridgeError.Disconnected);
        _document = document;
        _revision = 0;
        _applied = false;
    }

    private async Task ActivateAsync(ClientSession session, CancellationToken ct)
    {
        _account = new();
        _active = session;
        try
        {
            await resources.ActivateAsync(session.User.Id, session.Token, _account.Token, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            await ReleaseAsync(clearVault: false).ConfigureAwait(false);
            throw;
        }
    }

    private async Task ReleaseAsync(bool clearVault)
    {
        // Once revocation starts, an interrupted document cannot abandon the cleanup.
        _clearing |= clearVault;
        try
        {
            if (_account != null) await _account.CancelAsync().ConfigureAwait(false);
            if (_active != null) await resources.ReleaseAsync(_active.User.Id).ConfigureAwait(false);
            _account?.Dispose();
            _account = null;
            _active = null;
        }
        finally
        {
            if (_clearing) await vault.ClearAsync(CancellationToken.None).ConfigureAwait(false);
        }
        _clearing = false;
    }

    public async ValueTask DisposeAsync()
    {
        await _transition.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            await ReleaseAsync(clearVault: false).ConfigureAwait(false);
        }
        finally { _transition.Release(); }
    }
}
