using System.Net;
using InfiniteGPU.MobileProvider;

internal static partial class PhoneProviderTests
{
    private static async Task CheckDirectPermissionAsync()
    {
        var local = PhoneDirectPath.WithLocalAccess;
        var global = PhoneDirectPath.PublicOnly(IPAddress.Parse("2606:4700:4700::1111"));
        var changed = PhoneDirectPath.PublicOnly(IPAddress.Parse("2606:4700:4700::1234"));
        var restricted = Resources with { DirectPath = global };
        var denied = Resources with { DirectPath = default };
        Check(local.Permits(Resources) && !local.Permits(restricted) && !local.Permits(denied));
        Check(global.Permits(restricted) && !global.Permits(restricted with { DirectPath = changed }));
        Check(!global.Permits(restricted with { SharingAllowed = false }));
        Check(!global.Permits(restricted with { Wifi = false }));
        foreach (var address in new[] { "127.0.0.1", "192.168.1.1", "::ffff:192.168.1.1", "::1", "fe80::2", "fd00::7", "ff02::1" })
            Check(!PhoneDirectPath.PublicOnly(IPAddress.Parse(address)).Available);
        var direct = Preferences with { Direct = true };
        var storedOnly = denied.Offer(direct);
        Check(!storedOnly.DirectRegions && storedOnly.Engines?.PortableRegions == true);
        Check(!restricted.Offer(Preferences).DirectRegions);
        Check(restricted.Offer(direct).DirectRegions == PhoneDirect.Available);

        var policy = new TestPolicy { ServiceAvailable = true, ResourcesNow = denied };
        var worker = new ConnectingWorker();
        await using var provider = new PhoneProvider(policy, worker, default);
        await provider.ChangeAsync(new(false, provider.Status().Generation, direct), default);
        Check(!policy.Running && policy.DirectChanges.Count == 0);
        await provider.ChangeAsync(new(true, provider.Status().Generation, direct), default);
        await worker.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(policy.DirectChanges is [true] && provider.Status() is { Enabled: true, Direct: true });
        await provider.ChangeAsync(new(true, provider.Status().Generation, direct), default);
        Check(policy.DirectChanges is [true]);
        await provider.ChangeAsync(new(true, provider.Status().Generation, Preferences), default);
        Check(policy.DirectChanges is [true, false] && provider.Status() is { Enabled: true, Direct: false });
        await provider.StopSharingAsync();
        Check(!policy.Running);
        Console.WriteLine("PASS LAN denial keeps stored execution and explicit direct preference. Public IPv6 is bound to the active address. Revocation cancels the channel.");
    }
}
