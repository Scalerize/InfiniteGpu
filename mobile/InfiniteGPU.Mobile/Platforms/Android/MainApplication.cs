using Android.App;
using Android.Runtime;

namespace InfiniteGPU.Mobile;

[Application]
public sealed class MainApplication(nint handle, JniHandleOwnership ownership)
    : MauiApplication(handle, ownership)
{
    public override void OnCreate()
    {
#if MOBILE_ONLINE
        // The worker needs the Android runtime provider but no MAUI services, UI or account state.
        if (ProcessName == PackageName + Bridge.KernelService.ProcessSuffix) return;
#endif
        base.OnCreate();
    }

    protected override MauiApp CreateMauiApp() =>
        MauiApp.CreateBuilder().UseMauiApp<App>().Build();
}
