namespace InfiniteGPU.MobileProvider;

internal enum ExternalSupply { Unknown, Unplugged, Mains, Usb, Wireless, Dock }
internal enum BatteryFlow { Unknown, Charging, Full, NotCharging, Discharging }
internal enum SupplyState { UnknownSource, Unplugged, UnknownBattery, Low, Discharging, UnknownCurrent, Stabilizing, Ready }

internal readonly record struct PowerReading(ExternalSupply Source, BatteryFlow Flow, bool Present,
    bool Low, int CurrentNow, int CurrentAverage)
{
    // Android reports signed net battery current. Unsupported int properties return Int32.MinValue.
    // A flat battery level under a vendor charging limit is compatible with external power.
    internal SupplyState Evaluate()
    {
        if (Source == ExternalSupply.Unplugged) return SupplyState.Unplugged;
        if (Source is not (ExternalSupply.Mains or ExternalSupply.Usb or ExternalSupply.Wireless or ExternalSupply.Dock))
            return SupplyState.UnknownSource;
        if (!Present) return SupplyState.UnknownBattery;
        if (Low) return SupplyState.Low;
        if (Flow == BatteryFlow.Discharging) return SupplyState.Discharging;
        if (Flow is not (BatteryFlow.Charging or BatteryFlow.Full or BatteryFlow.NotCharging))
            return SupplyState.UnknownBattery;

        int current = CurrentNow != int.MinValue ? CurrentNow : CurrentAverage;
        if (current == int.MinValue)
            return Flow == BatteryFlow.NotCharging ? SupplyState.UnknownCurrent : SupplyState.Ready;
        return current < 0 ? SupplyState.Discharging : SupplyState.Ready;
    }
}

/// <summary>Call with readings in acquisition order. Loss of power vetoes work immediately.</summary>
internal sealed class PhonePowerGuard(TimeProvider clock)
{
    // The provider checks every two seconds. A gap in observations cannot count as steady power.
    private static readonly TimeSpan Recovery = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(5);
    private ExternalSupply _source;
    private long _since, _last;
    private volatile SupplyState _state = SupplyState.UnknownSource;

    internal SupplyState State => _state;

    internal SupplyState Record(PowerReading reading)
    {
        var state = reading.Evaluate();
        if (state == SupplyState.Ready)
        {
            long now = clock.GetTimestamp();
            if (_state is not (SupplyState.Ready or SupplyState.Stabilizing) || _source != reading.Source ||
                clock.GetElapsedTime(_last, now) > MaxGap || now < _last)
                _since = now;
            _last = now;
            _source = reading.Source;
            if (clock.GetElapsedTime(_since, now) < Recovery) state = SupplyState.Stabilizing;
        }
        _state = state;
        return state;
    }
}
