using InfiniteGPU.MobileProvider;

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>Android 10 and earlier cannot remove INTERNET from just the compute process.</summary>
internal sealed class AndroidKernelHost : IKernelHost
{
    internal static readonly AndroidKernelHost Instance = new();
    private static readonly KernelReadiness Check = new(Instance);

    internal static bool Supported =>
#if MOBILE_ONLINE
        OperatingSystem.IsAndroidVersionAtLeast(30);
#else
        false;
#endif

    internal static bool Verified => Supported && Check.Verified;

    internal static Task<bool> IsReadyAsync(CancellationToken ct) =>
        Supported ? Check.IsReadyAsync(ct) : Task.FromResult(false);

    public Task<IKernelChannel> OpenAsync(CancellationToken ct)
    {
#if MOBILE_ONLINE
        if (Supported) return KernelConnection.BindAsync(ct);
#endif
        throw new PlatformNotSupportedException();
    }
}
