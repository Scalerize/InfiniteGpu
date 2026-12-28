using Android.Content;
using Android.Net;
using Android.OS;
using InfiniteGPU.ClientBridge;
using InfiniteGPU.MobileProvider;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Uri = System.Uri;

namespace InfiniteGPU.Mobile.Bridge;

internal sealed class AndroidPhonePolicy(Uri api, string account, string device, Func<bool> foreground,
    PhoneSharingGuard guard, AndroidSharing service) : IPhonePolicy
{
    private readonly string _key = "sharing.limits.v2." + Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes($"{api.OriginalString}\n{account}\n{device}")));
    private readonly AndroidPhonePower _power = new();

    internal SupplyState PowerStatus => _power.Status;

    public void SetReady(bool ready) => service.SetReady(ready);
    public void SetDirect(bool requested) => service.SetDirect(requested, () =>
        guard.SharingAllowed && AndroidKernelHost.Verified && foreground());
    public void Stop() => service.Stop();

    internal static bool CanShareNetwork(NetworkCapabilities? caps) => caps != null && PhoneResources.CanShareNetwork(
        caps.HasTransport(TransportType.Wifi), caps.HasTransport(TransportType.Cellular),
        caps.HasCapability(NetCapability.Validated), caps.HasCapability(NetCapability.NotMetered));

    public PhoneResources Sample()
    {
        try
        {
            var app = Android.App.Application.Context;
            var battery = app.GetSystemService(Context.BatteryService) as BatteryManager;
            var supply = _power.Sample(app, battery);
            var reading = AndroidMetrics.ReadBudget(battery);
            using var directory = app.FilesDir;
            using var disk = directory?.AbsolutePath is { } path ? new StatFs(path) : null;
            var manager = app.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
            using var network = manager?.ActiveNetwork;
            using var caps = network == null ? null : manager?.GetNetworkCapabilities(network);
            bool wifi = CanShareNetwork(caps);
            var power = app.GetSystemService(Context.PowerService) as PowerManager;
            // Another app may be receiving input. Do not monitor other apps or infer idle from our View alone.
            bool usable = PhoneResources.CanRun(service.Active, power?.IsInteractive,
                foreground() && reading.Foreground, reading.Unlocked);
            bool Authorized() => guard.SharingAllowed && AndroidKernelHost.Verified;
            bool Ready() => usable && guard.Idle && Authorized();
            return new(reading.Total, reading.Available, reading.LowMemoryThreshold, disk?.TotalBytes ?? 0,
                disk?.AvailableBytes ?? 0, System.Environment.ProcessorCount, reading.BatteryPercent,
                supply == SupplyState.Ready, reading.PowerSaving, usable,
                reading.Cool, wifi, reading.LowMemory, AndroidMetrics.Cached, Authorized(), guard.Idle,
                AndroidMetrics.Provider(Ready))
            {
                BatteryLow = supply == SupplyState.Low,
                DirectPath = wifi && service.DirectRequested && Authorized()
                    ? DirectPath(app, manager, network) : default
            };
        }
        catch (Exception)
        {
            // Missing system data means no work. Keep pause available even when platform services fail.
            return new(0, 0, 0, 0, 0, 1, 0, false, true, false, false, false, true);
        }
    }

    private static PhoneDirectPath DirectPath(Context context, ConnectivityManager? manager, Network? network)
    {
        try
        {
            if (AndroidDirect.LocalAllowed(context)) return PhoneDirectPath.WithLocalAccess;
            if (network == null || manager == null) return default;

            // Use only addresses of the active, validated Wi-Fi link. No discovery
            // traffic and no enumeration of interfaces belonging to other networks.
            using var link = manager.GetLinkProperties(network);
            if (link?.LinkAddresses is not { } addresses) return default;
            foreach (var address in addresses)
            {
                using var inet = address.Address;
                if (!System.Net.IPAddress.TryParse(inet?.HostAddress, out var ip)) continue;
                var path = PhoneDirectPath.PublicOnly(ip);
                if (path.Available) return path;
            }
        }
        catch (Exception)
        {
            // A disappearing link cannot invalidate the normal, stored result.
        }
        return default;
    }

    public Task<ShareSettings?> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string value = Preferences.Default.Get(_key, string.Empty);
        try
        {
            if (value.Length is > 0 and <= 4096)
                return Task.FromResult(JsonSerializer.Deserialize(value, BridgeJson.Default.ShareSettings));
        }
        catch (JsonException) { }
        return Task.FromResult<ShareSettings?>(null);
    }

    public Task WriteAsync(ShareSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Preferences.Default.Set(_key, JsonSerializer.Serialize(settings, BridgeJson.Default.ShareSettings));
        return Task.CompletedTask;
    }

    public Task StartAsync(ShareSettings settings, CancellationToken ct) =>
        MainThread.InvokeOnMainThreadAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            if (!AndroidKernelHost.Verified || !foreground() || !guard.SharingAllowed)
                throw new BridgeException(BridgeError.Unsupported);
            guard.Interact();
            await service.StartAsync(ct);
            if (settings.Accelerators && foreground() && AndroidMetrics.Cached == null)
            {
                try { await AndroidMetrics.ReadAsync(ct); }
                catch (Exception) when (!ct.IsCancellationRequested) { /* CPU only until a probe succeeds. */ }
            }
        });
}
