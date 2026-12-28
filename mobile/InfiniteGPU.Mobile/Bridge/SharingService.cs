#if MOBILE_ONLINE
using Android.App;
using Android.Content;
using Android.OS;
using AndroidX.Core.App;
using NotificationManager = Android.App.NotificationManager;

namespace InfiniteGPU.Mobile.Bridge;

[Service(Name = "com.scalerize.infinitegpu.SharingService", Exported = false)]
public sealed class SharingService : Service
{
    internal const string StartAction = "com.scalerize.infinitegpu.START_SHARING";
    internal const string Session = "session";
    private const string StopAction = "com.scalerize.infinitegpu.STOP_SHARING";
    private const string Channel = "resource-sharing";
    private const int NotificationId = 2104;
    private AndroidSharing? _owner;
    private SharingPower? _power;
    private bool _ready;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var owner = AndroidSharing.Resolve(intent?.GetStringExtra(Session));
        if (owner == null || intent?.Action != StartAction)
        {
            if (owner != null && intent?.Action == StopAction) owner.StoppedByAndroid();
            if (_owner == null) StopSelfResult(startId);
            return StartCommandResult.NotSticky;
        }
        try
        {
            if (_owner == owner) return StartCommandResult.NotSticky;
            _owner = owner;
            var manager = GetSystemService(NotificationService) as NotificationManager
                ?? throw new InvalidOperationException();
            using var channel = new NotificationChannel(Channel, "Resource sharing", NotificationImportance.Low);
            manager.CreateNotificationChannel(channel);
            using var notification = BuildNotification(owner, false);
            StartForeground(NotificationId, notification);
            _power = new SharingPower(owner.Interrupt);
            _power.Listen();
            owner.Attached(this);
        }
        catch (Exception)
        {
            Finish();
            owner.StoppedByAndroid();
        }
        return StartCommandResult.NotSticky;
    }

    private Notification BuildNotification(AndroidSharing owner, bool ready)
    {
        const PendingIntentFlags flags = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
        using var launch = PackageManager!.GetLaunchIntentForPackage(PackageName!) ?? throw new InvalidOperationException();
        using var open = PendingIntent.GetActivity(this, 0, launch, flags);
        using var intent = new Intent(this, typeof(SharingService)).SetAction(StopAction).PutExtra(Session, owner.Id);
        using var cancel = PendingIntent.GetService(this, 1, intent, flags);
        using var builder = new NotificationCompat.Builder(this, Channel);
        builder.SetSmallIcon(Resource.Drawable.sharing);
        builder.SetContentTitle("InfiniteGPU");
        builder.SetContentText(ready ? "Sharing this phone" : "Sharing paused");
        builder.SetContentIntent(open);
        builder.SetOngoing(true);
        builder.SetOnlyAlertOnce(true);
        builder.SetForegroundServiceBehavior(NotificationCompat.ForegroundServiceImmediate);
        builder.AddAction(0, "Stop sharing", cancel);
        return builder.Build() ?? throw new InvalidOperationException();
    }

    internal void SetReady(bool ready)
    {
        if (_owner == null || _power == null) return;
        try
        {
            _power.Hold(ready);
            if (_ready == ready) return;
            _ready = ready;
            RefreshNotification();
        }
        catch (Exception) { _owner?.StoppedByAndroid(); }
    }

    // Android may have hidden the initial notification while the permission prompt was open.
    internal void RefreshNotification()
    {
        if (_owner == null) return;
        using var notification = BuildNotification(_owner, _ready);
        var manager = GetSystemService(NotificationService) as NotificationManager;
        manager?.Notify(NotificationId, notification);
    }

    internal void Finish()
    {
        _owner = null;
        _ready = false;
        _power?.Dispose();
        _power = null;
        StopForeground(StopForegroundFlags.Remove);
        StopSelf();
    }

    public override void OnDestroy()
    {
        var owner = _owner;
        _owner = null;
        _power?.Dispose();
        _power = null;
        owner?.StoppedByAndroid();
        base.OnDestroy();
    }
}
#endif
