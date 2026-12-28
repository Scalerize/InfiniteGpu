using System.Text.Json;
using InfiniteGPU.ClientBridge;
using InfiniteGPU.MobileProvider;

namespace InfiniteGPU.Mobile.Bridge;

internal sealed class AndroidPhoneHost(Uri api, SessionVerifier verifier, Func<string, Task> revoke) : IAndroidBridgeHost
{
    private PhoneProvider? _provider;
    private PhoneDownloads? _downloads;
    private PhoneSharingGuard? _guard;
    private volatile bool _foreground;

    private AndroidSharing? _service;
    private bool Available => _foreground || Volatile.Read(ref _service)?.Active == true;

    private void AvailabilityChanged()
    {
        bool available = Available;
        Volatile.Read(ref _guard)?.SetHostAvailable(available);
        Volatile.Read(ref _provider)?.SetHostAvailable(available);
    }

    public MobileFeatures Features => MobileFeatures.HardwareMetrics |
        (OperatingSystem.IsAndroidVersionAtLeast(29) ? MobileFeatures.FileSave : MobileFeatures.None) |
        (AndroidKernelHost.Supported ? MobileFeatures.Sharing : MobileFeatures.None);

    public void SetForeground(bool foreground)
    {
        if (_foreground == foreground) return;
        _foreground = foreground;
        // Switching away and coming back are both user activity, even if the service stayed alive.
        if (Volatile.Read(ref _service) is { Active: true } service)
        {
            Interact();
            if (!foreground) Volatile.Read(ref _provider)?.Suspend();
            else service.ResumeDirect();
        }
        AvailabilityChanged();
    }

    internal void Interact() => Volatile.Read(ref _guard)?.Interact();

    public async Task ActivateAsync(string verifiedAccount, string token, CancellationToken lifetime, CancellationToken ct)
    {
        string device = AndroidBridgeSession.InstallationId();
        PhoneProvider? active = null;
        void StopSharing() { if (active != null) _ = active.StopSharingAsync(); }
        var guard = new PhoneSharingGuard(verifiedAccount, verifier.LastVerified, _foreground,
            cancellation => verifier.VerifyAsync(token, cancellation),
            () => active?.Suspend(),
            () => _ = RevokeAsync(), lifetime, initialCheckStarted: verifier.LastCheckStarted, disabled: StopSharing);
        try
        {
            guard.ObserveSession(verifier, token);
            var service = new AndroidSharing(AvailabilityChanged, () =>
            {
                guard.Interact();
                active?.Suspend();
            }, StopSharing);
            var policy = new AndroidPhonePolicy(api, verifiedAccount, device, () => _foreground, guard, service);
            var provider = await PhoneProvider.CreateAsync(api, verifiedAccount, device, token, policy,
                AndroidKernelHost.Instance, lifetime, ct)
                .ConfigureAwait(false);
            if (Interlocked.CompareExchange(ref _provider, provider, null) != null)
            {
                await provider.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException("The previous account is still active.");
            }
            active = provider;
            Volatile.Write(ref _guard, guard);
            Volatile.Write(ref _service, service);
            AvailabilityChanged();
            Volatile.Write(ref _downloads, new PhoneDownloads(api, token, lifetime, provider.Transfers));
        }
        catch
        {
            await guard.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        async Task RevokeAsync()
        {
            try { await revoke(token).ConfigureAwait(false); }
            catch (Exception) { /* Resource release already canceled this account. */ }
        }
    }

    public async Task ReleaseAsync(string verifiedAccount)
    {
        var provider = Interlocked.Exchange(ref _provider, null);
        Interlocked.Exchange(ref _service, null)?.Stop();
        var guard = Interlocked.Exchange(ref _guard, null);
        var downloads = Interlocked.Exchange(ref _downloads, null);
        try
        {
            if (guard != null) await guard.DisposeAsync().ConfigureAwait(false);
            if (downloads != null) await downloads.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (provider != null) await provider.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal JsonElement Files(BridgeCall call, Action<PhoneDownloadProgress> report)
    {
        var files = Volatile.Read(ref _downloads) ?? throw new BridgeException(BridgeError.Unsupported);
        if (call.Name == "files:cancel")
            return JsonSerializer.SerializeToElement(files.Cancel(call.Read(BridgeJson.Default.CancelFileRequest).Id),
                MobileJson.Default.Boolean);
        var request = call.Read(BridgeJson.Default.FileRequest);
        var started = files.TryStart(request, new AndroidDestination(() => _foreground), report);
        return JsonSerializer.SerializeToElement(started ? "started" : "busy", MobileJson.Default.String);
    }

    internal void CancelDownload() => Volatile.Read(ref _downloads)?.Cancel();

    public async Task<JsonElement?> InvokeAsync(BridgeCall call, CancellationToken ct)
    {
        if (call.Name is "runtime:getState" or "frontend:ready" or "frontend:requestRuntimeState")
            return JsonSerializer.SerializeToElement(new RuntimeState(false, AndroidKernelHost.Verified, DateTimeOffset.UtcNow),
                MobileJson.Default.RuntimeState);

        if (call.Name == "hardware:getMetrics")
        {
            var owner = Volatile.Read(ref _provider);
            var metrics = await AndroidMetrics.ReadAsync(ct).ConfigureAwait(false);
            // Never mix observations of two accounts across a slow hardware calibration.
            var network = owner != null && ReferenceEquals(owner, Volatile.Read(ref _provider))
                ? owner.Transfers.Read() : default;
            return JsonSerializer.SerializeToElement(network.ApplyTo(metrics.Summary), MobileJson.Default.DeviceMeasurementsDto);
        }
        var provider = Volatile.Read(ref _provider) ?? throw new BridgeException(BridgeError.Unsupported);
        return call.Name switch
        {
            "provider:getSharing" => await Task.Run(async () =>
            {
                if (_foreground && Volatile.Read(ref _guard)?.SharingAllowed == true && !AndroidKernelHost.Verified)
                    await AndroidKernelHost.IsReadyAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return provider.Read();
            }, ct).ConfigureAwait(false),
            "provider:setSharing" => await Task.Run(() =>
                provider.ChangeAsync(call.Read(BridgeJson.Default.ShareRequest), ct), ct).ConfigureAwait(false),
            _ => throw new BridgeException(BridgeError.Unsupported)
        };
    }
}
