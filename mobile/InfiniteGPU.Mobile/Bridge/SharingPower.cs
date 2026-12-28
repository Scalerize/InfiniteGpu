#if MOBILE_ONLINE
using Android.Content;
using Android.Net;
using Microsoft.Maui.ApplicationModel;
using Android.OS;

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>Only a short, renewable CPU lock while eligible. Android may turn the display off.</summary>
internal sealed class SharingPower(Action suspend) : IDisposable
{
    private readonly Context _app = Android.App.Application.Context;
    private PowerReceiver? _power;
    private WifiCallback? _wifi;
    private PowerManager.WakeLock? _wake;
    private long _renew;
    private bool _disposed;

    internal void Hold(bool ready)
    {
        if (_disposed) return;
        if (!ready)
        {
            if (_wake?.IsHeld == true) _wake.Release();
            return;
        }
        long now = SystemClock.ElapsedRealtime();
        if (_wake?.IsHeld == true && now < _renew) return;
        if (_wake == null)
        {
            var manager = _app.GetSystemService(Context.PowerService) as PowerManager;
            _wake = manager?.NewWakeLock(WakeLockFlags.Partial, "InfiniteGPU:Sharing")
                ?? throw new InvalidOperationException();
            _wake.SetReferenceCounted(false);
        }
        _wake.Acquire(30_000);
        _renew = now + 15_000;
    }

    internal void Listen()
    {
        var power = new PowerReceiver(Interrupt);
        using var filter = new IntentFilter(Intent.ActionPowerDisconnected);
        filter.AddAction(Intent.ActionScreenOff);
        filter.AddAction(Intent.ActionScreenOn);
        // Receiver is scoped to these protected system broadcasts only.
        _app.RegisterReceiver(power, filter);
        _power = power;
        var networks = _app.GetSystemService(Context.ConnectivityService) as ConnectivityManager
            ?? throw new InvalidOperationException();
        _wifi = new WifiCallback(Interrupt);
        networks.RegisterDefaultNetworkCallback(_wifi);
    }

    private void Interrupt()
    {
        // Network callbacks run on a connectivity thread, never query Android synchronously from them.
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_disposed || _power == null) return;
            Hold(false);
            suspend();
        });
    }

    private void Release()
    {
        if (_wake?.IsHeld == true) _wake.Release();
        _wake?.Dispose();
        _wake = null;
        if (_power != null)
        {
            try { _app.UnregisterReceiver(_power); }
            catch (Java.Lang.IllegalArgumentException) { }
            _power.Dispose();
            _power = null;
        }
        if (_wifi != null)
        {
            try
            {
                var networks = _app.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
                networks?.UnregisterNetworkCallback(_wifi);
            }
            catch (Java.Lang.RuntimeException) { }
            _wifi.Dispose();
            _wifi = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Release();
    }

    private sealed class PowerReceiver(Action interrupt) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent) => interrupt();
    }

    private sealed class WifiCallback(Action interrupt) : ConnectivityManager.NetworkCallback
    {
        public override void OnLost(Network network) => interrupt();

        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities capabilities)
        {
            if (!AndroidPhonePolicy.CanShareNetwork(capabilities)) interrupt();
        }
    }
}
#endif
