using Android.App;
using Android.Content;
using Android.OS;
using InfiniteGPU.ClientBridge;
using InfiniteGPU.MobileProvider;
using Microsoft.Maui.ApplicationModel;
using AppContext = Android.App.Application;

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>A service can only attach to the live session that requested it from the visible app.</summary>
internal sealed class AndroidSharing
{
#if MOBILE_ONLINE
    private readonly Action availabilityChanged;
    private readonly Action interrupt;
    private readonly Action stop;
    internal AndroidSharing(Action availabilityChanged, Action interrupt, Action stop)
    {
        this.availabilityChanged = availabilityChanged;
        this.interrupt = interrupt;
        this.stop = stop;
    }

    internal bool Active => Volatile.Read(ref _active);
    internal bool DirectRequested => Volatile.Read(ref _direct);
    private bool _active;
    private bool _direct;
    private Task _notifications = Task.CompletedTask;
    private Func<bool>? _pendingDirect;
    private SharingService? _service;
    private TaskCompletionSource? _started;
    private static AndroidSharing? _current;
    internal string? Id { get; private set; }

    internal static AndroidSharing? Resolve(string? id) =>
        id != null && _current?.Id == id ? _current : null;

    internal async Task StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!MainThread.IsMainThread || _current != null || Platform.CurrentActivity is not { IsFinishing: false })
            throw new BridgeException(BridgeError.Unsupported);
        Id = Guid.NewGuid().ToString("N");
        _current = this;
        _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var app = AppContext.Context;
            using var intent = new Intent(app, typeof(SharingService)).SetAction(SharingService.StartAction)
                .PutExtra(SharingService.Session, Id);
            if (app.StartForegroundService(intent) == null) throw new InvalidOperationException();
            await _started.Task.WaitAsync(TimeSpan.FromSeconds(8), ct);
            if (!Active) throw new InvalidOperationException();
            // The system can still host the service if notifications were declined.
            if (OperatingSystem.IsAndroidVersionAtLeast(33)) _notifications = RequestNotificationAsync();
        }
        catch
        {
            Stop();
            ct.ThrowIfCancellationRequested();
            throw new BridgeException(BridgeError.Unsupported);
        }
    }

    internal void SetDirect(bool requested, Func<bool> foreground)
    {
        Volatile.Write(ref _direct, requested);
        if (!OperatingSystem.IsAndroidVersionAtLeast(37)) return;
        string? session = Id;
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (session == null || Id != session) return;
            _pendingDirect = requested && PhoneDirect.Available
                ? () => Active && DirectRequested && Id == session && foreground()
                : null;
            if (_pendingDirect != null) _ = AfterNotificationsAsync();
        });
    }

    private async Task AfterNotificationsAsync()
    {
        await _notifications;
        ResumeDirect();
    }

    // Permission results can arrive before MAUI has reactivated the window.
    // Only the explicit request for this same live service can survive that transition.
    internal void ResumeDirect()
    {
        if (!_notifications.IsCompleted || _pendingDirect is not { } allowed || !allowed()) return;
        _pendingDirect = null;
        _ = AndroidDirect.RequestAsync(_notifications, allowed);
    }

    private async Task RequestNotificationAsync()
    {
        try
        {
            if (await Permissions.CheckStatusAsync<Permissions.PostNotifications>() != PermissionStatus.Granted &&
                !Preferences.Default.Get("android.sharing.notifications.requested", false))
            {
                Preferences.Default.Set("android.sharing.notifications.requested", true);
                if (await Permissions.RequestAsync<Permissions.PostNotifications>() == PermissionStatus.Granted)
                    _service?.RefreshNotification();
            }
        }
        catch (Exception) { /* Notification visibility is controlled by Android. */ }
    }

    internal void Attached(SharingService service)
    {
        _service = service;
        Volatile.Write(ref _active, true);
        availabilityChanged();
        _started?.TrySetResult();
    }

    internal void Interrupt() => interrupt();

    internal void StoppedByAndroid()
    {
        if (_current != this) return;
        Stop();
        stop();
    }

    internal void SetReady(bool ready) => MainThread.BeginInvokeOnMainThread(() => _service?.SetReady(ready));

    internal void Stop() => MainThread.BeginInvokeOnMainThread(() =>
    {
        if (_current != this) return;
        _current = null;
        Id = null;
        _started?.TrySetCanceled();
        _started = null;
        _pendingDirect = null;
        Volatile.Write(ref _active, false);
        Volatile.Write(ref _direct, false);
        var service = _service;
        _service = null;
        service?.Finish();
        availabilityChanged();
    });
#else
    internal AndroidSharing(Action availabilityChanged, Action interrupt, Action stop) { }
    internal bool Active => false;
    internal bool DirectRequested => false;
    internal void SetDirect(bool requested, Func<bool> foreground) { }
    internal void ResumeDirect() { }
    internal Task StartAsync(CancellationToken ct) => throw new BridgeException(BridgeError.Unsupported);
    internal void SetReady(bool ready) { }
    internal void Stop() { }
#endif
}
