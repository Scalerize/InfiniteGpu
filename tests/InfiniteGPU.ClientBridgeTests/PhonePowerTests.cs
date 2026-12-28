using InfiniteGPU.MobileProvider;

internal static partial class PhoneProviderTests
{
    internal static void CheckExternalPower()
    {
        const int missing = int.MinValue;
        var hold = new PowerReading(ExternalSupply.Usb, BatteryFlow.NotCharging, true, false, 0, missing);
        foreach (var source in new[] { ExternalSupply.Mains, ExternalSupply.Usb, ExternalSupply.Wireless, ExternalSupply.Dock })
        {
            var sample = hold with { Source = source };
            foreach (var flow in new[] { BatteryFlow.Charging, BatteryFlow.Full, BatteryFlow.NotCharging })
            {
                var powered = sample with { Flow = flow };
                Check(powered.Evaluate() == SupplyState.Ready);
                Check((powered with { CurrentNow = 2, CurrentAverage = -10 }).Evaluate() == SupplyState.Ready);
                Check((powered with { CurrentNow = -1, CurrentAverage = 15 }).Evaluate() == SupplyState.Discharging);
                Check((powered with { CurrentNow = missing, CurrentAverage = -1 }).Evaluate() == SupplyState.Discharging);
                Check((powered with { CurrentNow = missing, CurrentAverage = 0 }).Evaluate() == SupplyState.Ready);
                Check((powered with { CurrentNow = missing }).Evaluate() ==
                    (flow == BatteryFlow.NotCharging ? SupplyState.UnknownCurrent : SupplyState.Ready));
            }
            Check((sample with { Flow = BatteryFlow.Discharging, CurrentNow = 15 }).Evaluate() == SupplyState.Discharging);
            Check((sample with { Flow = BatteryFlow.Unknown }).Evaluate() == SupplyState.UnknownBattery);
            Check((sample with { Present = false }).Evaluate() == SupplyState.UnknownBattery);
            Check((sample with { Low = true }).Evaluate() == SupplyState.Low);
        }
        Check(default(PowerReading).Evaluate() == SupplyState.UnknownSource);
        Check((hold with { Source = (ExternalSupply)99 }).Evaluate() == SupplyState.UnknownSource);
        Check((hold with { Source = ExternalSupply.Unplugged, Flow = BatteryFlow.Charging }).Evaluate() == SupplyState.Unplugged);

        var clock = new TestClock();
        var power = new PhonePowerGuard(clock);
        void Sample(PowerReading sample, SupplyState expected, int seconds = 1)
        {
            clock.Advance(seconds);
            Check(power.Record(sample) == expected && power.State == expected);
            var budget = Resources with { Battery = 80, Charging = power.State == SupplyState.Ready };
            if (expected == SupplyState.Ready) Check(budget.Offer(Preferences).CpuCoreCount == 1);
            else Throws<InvalidOperationException>(() => budget.Offer(Preferences));
        }
        for (int i = 0; i < 10; i++) Sample(hold, SupplyState.Stabilizing);
        Sample(hold, SupplyState.Ready);
        for (int i = 0; i < 15; i++)
        {
            Sample(hold with { CurrentNow = -1 }, SupplyState.Discharging);
            Sample(hold, SupplyState.Stabilizing);
        }
        Sample(hold, SupplyState.Stabilizing, 5);
        Sample(hold, SupplyState.Stabilizing, 6);
        Sample(hold, SupplyState.Stabilizing, 5);
        Sample(hold, SupplyState.Ready, 5);
        Sample(hold with { Source = ExternalSupply.Unplugged }, SupplyState.Unplugged);
        Sample(hold, SupplyState.Stabilizing);
        var wireless = hold with { Source = ExternalSupply.Wireless };
        Sample(wireless, SupplyState.Stabilizing, 5);
        Sample(wireless, SupplyState.Stabilizing, 5);
        Sample(wireless, SupplyState.Ready, 5);
        foreach (int percent in new[] { 25, 68, 80, 85, 100 })
            Check((Resources with { Battery = percent }).Suspension == null);
        foreach (var blocked in new[]
        {
            Resources with { Battery = 24 }, Resources with { Battery = 101 }, Resources with { BatteryLow = true },
            Resources with { PowerSaving = true }, Resources with { Cool = false }, Resources with { Idle = false },
            Resources with { Wifi = false }, Resources with { Charging = false }
        })
            Throws<InvalidOperationException>(() => blocked.Offer(Preferences));
        Check((Resources with { BatteryLow = true }).Suspension == "battery");
        Check((Resources with { Charging = false }).Suspension == "charging");
        Console.WriteLine("PASS external power on USB, mains, wireless and dock, idle capped battery, unknown readings, immediate discharge veto, 10 s stable recovery.");
    }
}
