using Android.Content;
using Android.Content.PM;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;
using System.Runtime.Versioning;

namespace InfiniteGPU.Mobile.Bridge;

internal static class AndroidDirect
{
    private const string Requested = "android.sharing.local_network.requested";

    internal static bool LocalAllowed(Context context) =>
        !OperatingSystem.IsAndroidVersionAtLeast(37) ||
        context.CheckSelfPermission(Android.Manifest.Permission.AccessLocalNetwork) == Permission.Granted;

    [SupportedOSPlatform("android37.0")]
    private sealed class LocalNetwork : Permissions.BasePlatformPermission
    {
        public override (string androidPermission, bool isRuntime)[] RequiredPermissions =>
            [(Android.Manifest.Permission.AccessLocalNetwork, true)];
    }

    // Called only on an explicit transition to direct sharing. A notification
    // prompt may still be open. Do not retain consent past a stop or sign-out.
    internal static async Task RequestAsync(Task notifications, Func<bool> active)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(37)) return;
        try
        {
            await notifications;
            if (!active() || Preferences.Default.Get(Requested, false) ||
                LocalAllowed(Android.App.Application.Context) ||
                Platform.CurrentActivity is not { IsFinishing: false, IsDestroyed: false } || !active())
                return;
            Preferences.Default.Set(Requested, true);
            await Permissions.RequestAsync<LocalNetwork>();
        }
        catch (Exception)
        {
            // Permission dialogs are optional. The system check below remains authoritative.
        }
    }
}
