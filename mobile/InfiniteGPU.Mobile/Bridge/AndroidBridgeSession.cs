using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.ClientBridge;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.MobileProvider;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;

namespace InfiniteGPU.Mobile.Bridge;

internal sealed class AndroidBridgeSession : IAccountResources
{
    private sealed record AccountScope(CancellationToken Lifetime, NativeTools Tools);
    private AccountScope? _active;
    private volatile bool _foreground = true;
    internal CancellationToken? SignedInLifetime => Volatile.Read(ref _active)?.Lifetime;
    private Task<bool>? _pendingUpdate;
    internal string? ApiOrigin { get; }
    internal string? StorageOrigin { get; }
    private readonly IAndroidBridgeHost? _host;
    private readonly SessionVerifier? _verifier;
    private readonly ClientSessions? _sessions;
    internal Action<BridgeDocument, JsonElement>? PublishDownload { get; set; }
    internal bool Offline => _sessions == null;
    internal BridgeContract Contract { get; }

    internal AndroidBridgeSession(Uri? apiOrigin, IAndroidBridgeHost? host)
    {
        var features = MobileFeatures.None;
        if (apiOrigin != null)
        {
            ApiOrigin = apiOrigin.OriginalString;
            StorageOrigin = "https://" + PhoneProvider.StorageHost(apiOrigin);
            _verifier = new SessionVerifier(apiOrigin);
            _host = host ?? new AndroidPhoneHost(apiOrigin, _verifier, RevokeAsync);
            _sessions = new ClientSessions(new AndroidSessionVault(ApiOrigin), _verifier, this);
            features = _host.Features | MobileFeatures.HardwareMetrics | MobileFeatures.Tools;
        }
        else if (host != null) throw new ArgumentException("An offline client cannot attach a provider.", nameof(host));

        Contract = BridgeContract.Phone(DeviceOperatingSystem.Android, AppInfo.Current.Version, features);
    }

    internal async Task<JsonElement?> HandleAsync(BridgeDocument document, BridgeCall call, CancellationToken ct)
    {
        var json = MobileJson.Default;
        switch (call.Name)
        {
            case "app:getVersion":
                // This describes callable methods. Readiness is evaluated for the authorized account
                // by provider:getSharing so starting the WebView never waits on the kernel process.
                return JsonSerializer.SerializeToElement(Contract, BridgeJson.Default.BridgeContract);
            case "auth:getSession":
                if (_sessions == null) return null;
                var restored = await _sessions.RestoreAsync(document, ct);
                return restored == null ? null : JsonSerializer.SerializeToElement(restored, BridgeJson.Default.ClientSession);
            case "auth:setToken":
                var update = call.Read(BridgeJson.Default.SessionUpdate);
                if (_sessions == null) return JsonSerializer.SerializeToElement(update.Token == null, json.Boolean);
                _pendingUpdate = _sessions.UpdateAsync(document, update, ct);
                return JsonSerializer.SerializeToElement(await _pendingUpdate, json.Boolean);
            case "device:getIdentifier":
                return JsonSerializer.SerializeToElement(new DeviceIdentity(InstallationId()), json.DeviceIdentity);
            case "hardware:getMetrics" when _host?.Features.HasFlag(MobileFeatures.HardwareMetrics) != true:
                return JsonSerializer.SerializeToElement((await AndroidMetrics.ReadAsync(ct)).Summary,
                    json.DeviceMeasurementsDto);
            case "runtime:getState" when _host == null:
            case "frontend:ready" when _host == null:
            case "frontend:requestRuntimeState" when _host == null:
                return JsonSerializer.SerializeToElement(new RuntimeState(false, false, DateTimeOffset.UtcNow), json.RuntimeState);
            case "app:changeTheme":
                var theme = call.Read(BridgeJson.Default.ThemeRequest);
                await MainThread.InvokeOnMainThreadAsync(() => WebAppearance.ApplyTheme(theme.IsDark, theme.FollowSystem == true));
                return null;
        }

        if (_host == null) throw new BridgeException(BridgeError.Unsupported);
        if (call.Name is "runtime:getState" or "frontend:ready" or "frontend:requestRuntimeState" or
            "hardware:getMetrics" or "error:retry" or "error:close") return await _host.InvokeAsync(call, ct);

        // React can mount the protected shell while the native account is still being verified.
        // Never start a new operation with a previous account or return its result after revocation.
        if (_pendingUpdate is { IsCompleted: false } pending) await pending.WaitAsync(ct);
        var account = Volatile.Read(ref _active) ?? throw new BridgeException(BridgeError.Unsupported);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, account.Lifetime);
        lifetime.Token.ThrowIfCancellationRequested();
        if (call.Name.StartsWith("tools:", StringComparison.Ordinal))
        {
            var value = await account.Tools.InvokeAsync(call.Name, call.Read(BridgeJson.Default.ToolCommand), lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            return value;
        }
        if (_host is AndroidPhoneHost phone && call.Name is "files:save" or "files:cancel")
        {
            return phone.Files(call, progress =>
            {
                if (!account.Lifetime.IsCancellationRequested)
                    PublishDownload?.Invoke(document, JsonSerializer.SerializeToElement(progress, json.PhoneDownloadProgress));
            });
        }
        var result = await _host.InvokeAsync(call, lifetime.Token);
        lifetime.Token.ThrowIfCancellationRequested();
        return result;
    }

    async Task IAccountResources.ActivateAsync(string verifiedAccount, string token,
        CancellationToken accountLifetime, CancellationToken ct)
    {
        if (_host != null) await _host.ActivateAsync(verifiedAccount, token, accountLifetime, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        InfiniteGPU.Tools.IJavaScriptSandbox? sandbox = null;
#if JAVASCRIPT_TOOLS
        sandbox = new AndroidJavaScript();
#endif
        var tools = new NativeTools(ApiOrigin!, verifiedAccount, new AndroidToolVault(), sandbox);
        Volatile.Write(ref _active, new AccountScope(accountLifetime, tools));
        tools.SetForeground(_foreground);
    }

    Task IAccountResources.ReleaseAsync(string verifiedAccount)
    {
        Interlocked.Exchange(ref _active, null)?.Tools.SetForeground(false);
        return _host?.ReleaseAsync(verifiedAccount) ?? Task.CompletedTask;
    }

    private static readonly Lazy<string> Installation = new(ReadInstallationId);
    internal static string InstallationId() => Installation.Value;

    private static string ReadInstallationId()
    {
        const string key = "device.installation.v1";
        string id = Preferences.Default.Get(key, string.Empty);
        if (Guid.TryParseExact(id, "D", out var value) && value != Guid.Empty) return id;
        id = Guid.NewGuid().ToString("D");
        Preferences.Default.Set(key, id);
        return id;
    }

    internal void SetForeground(bool visible)
    {
        _foreground = visible;
        Volatile.Read(ref _active)?.Tools.SetForeground(visible);
        if (_host is AndroidPhoneHost client) client.SetForeground(visible);
    }

    internal void Interact()
    {
        if (_host is AndroidPhoneHost client) client.Interact();
    }

    internal void CancelDownload()
    {
        if (_host is AndroidPhoneHost client) client.CancelDownload();
    }

    internal Task RevokeAsync(string rejectedToken) =>
        _sessions?.RevokeAsync(rejectedToken) ?? Task.CompletedTask;

    internal async Task StopAsync()
    {
        try
        {
            if (_sessions != null) await _sessions.DisposeAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Mobile session cleanup failed with {ex.GetType().Name}.");
        }
        finally { _verifier?.Dispose(); }
    }
}

internal sealed class AndroidSessionVault(string origin) : ISessionVault
{
    // Test hosts can change between builds. Never send a previous host's credentials to a new one.
    private readonly string _key = "account.session.v1." + Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(origin)));

    public async Task<ClientSession?> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var value = await SecureStorage.Default.GetAsync(_key);
        ct.ThrowIfCancellationRequested();
        if (value == null) return null;
        try { return JsonSerializer.Deserialize(value, BridgeJson.Default.ClientSession); }
        catch (JsonException)
        {
            await ClearAsync(CancellationToken.None);
            return null;
        }
    }

    public Task WriteAsync(ClientSession session, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return SecureStorage.Default.SetAsync(_key, JsonSerializer.Serialize(session, BridgeJson.Default.ClientSession));
    }

    public async Task ClearAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!SecureStorage.Default.Remove(_key) && await SecureStorage.Default.GetAsync(_key) != null)
            throw new InvalidOperationException("Secure storage could not clear the session.");
    }
}

internal sealed record DeviceIdentity(string Identifier);
internal sealed record RuntimeState(bool IsDevelopment, bool RuntimeReady, DateTimeOffset Timestamp);
internal sealed record Outbound(string Type, Guid DocumentId, string? RequestId, string? Name, JsonElement? Payload,
    string? ErrorCode)
{
    public override string ToString() => nameof(Outbound);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Outbound))]
[JsonSerializable(typeof(DeviceMeasurementsDto))]
[JsonSerializable(typeof(PhoneDownloadProgress))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(DeviceIdentity))]
[JsonSerializable(typeof(RuntimeState))]
internal partial class MobileJson : JsonSerializerContext;
