using Android.Content;
using Android.OS;
using InfiniteGPU.MobileProvider;

namespace InfiniteGPU.Mobile.Bridge;

internal sealed class AndroidPhonePower
{
    private readonly Lock _gate = new();
    private readonly PhonePowerGuard _guard = new(TimeProvider.System);

    internal SupplyState Status => _guard.State;

    internal SupplyState Sample(Context app, BatteryManager? battery)
    {
        lock (_gate)
        {
            PowerReading reading;
            try { reading = Read(app, battery); }
            catch (Java.Lang.RuntimeException) { reading = default; }
            return _guard.Record(reading);
        }
    }

    private static PowerReading Read(Context app, BatteryManager? battery)
    {
        // A null receiver queries the protected sticky broadcast without registering a listener.
        using var filter = new IntentFilter(Intent.ActionBatteryChanged);
        using var snapshot = app.RegisterReceiver(null, filter);
        if (snapshot == null || snapshot.Action != Intent.ActionBatteryChanged) return default;
        var source = ReadSource((BatteryPlugged)snapshot.GetIntExtra(BatteryManager.ExtraPlugged, -1));
        var flow = (BatteryStatus)snapshot.GetIntExtra(BatteryManager.ExtraStatus, -1) switch
        {
            BatteryStatus.Charging => BatteryFlow.Charging,
            BatteryStatus.Full => BatteryFlow.Full,
            BatteryStatus.NotCharging => BatteryFlow.NotCharging,
            BatteryStatus.Discharging => BatteryFlow.Discharging,
            _ => BatteryFlow.Unknown
        };
        int now = battery?.GetIntProperty((int)BatteryProperty.CurrentNow) ?? int.MinValue;
        int average = now == int.MinValue && battery != null
            ? battery.GetIntProperty((int)BatteryProperty.CurrentAverage) : int.MinValue;
        return new(source, flow, battery != null && snapshot.GetBooleanExtra(BatteryManager.ExtraPresent, false),
            snapshot.GetBooleanExtra(BatteryManager.ExtraBatteryLow, false), now, average);
    }

    private static ExternalSupply ReadSource(BatteryPlugged source)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && source == BatteryPlugged.Dock)
            return ExternalSupply.Dock;
        return source switch
        {
            0 => ExternalSupply.Unplugged,
            BatteryPlugged.Ac => ExternalSupply.Mains,
            BatteryPlugged.Usb => ExternalSupply.Usb,
            BatteryPlugged.Wireless => ExternalSupply.Wireless,
            _ => ExternalSupply.Unknown
        };
    }
}
