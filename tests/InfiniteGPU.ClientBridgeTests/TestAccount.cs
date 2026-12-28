using InfiniteGPU.ClientBridge;

internal sealed class TestAccount : ISessionVault, ISessionVerifier, IAccountResources
{
    internal Dictionary<string, string> Identities { get; } = new();
    internal ClientSession? Record { get; set; }
    internal int Starts { get; private set; }
    internal CancellationToken Lifetime { get; private set; }
    internal List<string> Released { get; } = [];

    public Task<ClientSession?> ReadAsync(CancellationToken ct) => Task.FromResult(Record);

    public Task WriteAsync(ClientSession session, CancellationToken ct)
    {
        Record = session;
        return Task.CompletedTask;
    }

    public Task ClearAsync(CancellationToken ct)
    {
        Record = null;
        return Task.CompletedTask;
    }

    public Task<string?> AccountAsync(string token, CancellationToken ct) =>
        Task.FromResult(Identities.GetValueOrDefault(token));

    public Task ActivateAsync(string verifiedAccount, string token, CancellationToken lifetime, CancellationToken ct)
    {
        Starts++;
        Lifetime = lifetime;
        return Task.CompletedTask;
    }

    public Task ReleaseAsync(string verifiedAccount)
    {
        if (!Lifetime.IsCancellationRequested) throw new InvalidOperationException();
        Released.Add(verifiedAccount);
        return Task.CompletedTask;
    }
}
