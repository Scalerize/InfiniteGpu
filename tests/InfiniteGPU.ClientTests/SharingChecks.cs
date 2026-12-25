using InfiniteGPU.Desktop.Services;

internal static class SharingChecks
{
    internal static void Run(ExecutionSettings settings)
    {
        static void Verify(bool value)
        {
            if (!value) throw new InvalidOperationException("Sharing identity or limit violation.");
        }
        var dir = Directory.CreateTempSubdirectory("InfiniteGPU-SharingChecks-");
        try
        {
            SharingPreferencesFile Open(string user = "A", string pc = "PC", string api = "demo") =>
                new(dir.FullName, api, user, pc);
            Verify(Open().Read() is { FirstSetup: true, Direct: false, Enabled: false });
            Open().Write(new(Direct: false, Enabled: true));
            Verify(Open().Read() is { FirstSetup: false, Direct: false, Enabled: true });
            var custom = new SharingPreferences(6, 48, 3, false, true, .01m, true);
            Open().Write(custom);
            Verify(Open().Read() == custom && !Open("B").Read().Enabled && !Open(pc: "B").Read().Enabled &&
                !Open(api: "B").Read().Enabled);
            CheckTrayAsync(Open().Read()).GetAwaiter().GetResult();
            var reduced = custom.Fit(SharingCapacity.Calculate(8, 3, 18, 2, settings.Language));
            Verify(reduced is { RamGiB: 2, CacheGiB: 10, Threads: 1 });
            Verify(reduced.OnnxMiB(settings.MaxCacheMiB) + reduced.Language(settings.MaxCacheMiB).CacheMiB == 10240);
            Verify(!SharingCapacity.Calculate(4, .5, 120, 1, settings.Language).Ready);
            Verify(!SharingCapacity.Calculate(0, double.NaN, .5, 1, settings.Language).Ready);
            Open().Write(custom with { Enabled = false });
            Verify(Open().Read() == custom with { Enabled = false });
            var file = dir.GetFiles("*.json", SearchOption.AllDirectories).Single();
            foreach (var invalid in new[] { "{", """{"Enabled":true}""", """{"Enabled":true,"ConsentVersion":1}""",
                """{"Enabled":true,"ConsentVersion":2,"RamGiB":-1}""" })
            {
                File.WriteAllText(file.FullName, invalid);
                Verify(!Open().Read().Enabled);
            }
            var live = new SharingSession();
            Verify(!live.Accepts(personal: true) && !live.Accepts(personal: false));
            live.OnIdentityChanged(true);
            Verify(live.Accepts(personal: true) && !live.Accepts(personal: false));
            var generation = live.Read(DateTimeOffset.UtcNow).Generation;
            live.OnIdentityChanged(false);
            live.OnIdentityChanged(true);
            Verify(!live.Enable(generation, true));
            generation = live.Read(DateTimeOffset.UtcNow).Generation;
            Verify(live.Enable(generation, true));
            Verify(live.Accepts(personal: true) && live.Accepts(personal: false));
            live.Pause();
            Verify(live.Accepts(personal: true) && !live.Accepts(personal: false));
            Verify(!live.Enable(generation, true));
            live.OnIdentityChanged(false);
            Verify(!live.Accepts(personal: true) && !live.Accepts(personal: false));
            Console.WriteLine("PASS sharing: persisted consent, explicit pause, account/PC/API scope, stale dialogs, cache and CPU budgets.");
        }
        finally
        {
            if (dir.FullName.StartsWith(Path.Combine(Path.GetTempPath(), "InfiniteGPU-SharingChecks-"), StringComparison.OrdinalIgnoreCase))
                dir.Delete(true);
        }
    }

    private static async Task CheckTrayAsync(SharingPreferences saved)
    {
        static void Check(bool success, string reason)
        {
            if (!success) throw new InvalidOperationException(reason);
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var transition = new SemaphoreSlim(1, 1);
        var session = new SharingSession();
        Task<bool> Close() => session.KeepInTrayAsync(transition, limit.Token);
        bool Enable() => session.Enable(session.Read(DateTimeOffset.UtcNow).Generation, saved.Direct);

        Check(!await session.KeepInTrayAsync(transition, limit.Token, TimeSpan.Zero),
            "Missing startup identity cannot keep an unknown account alive indefinitely.");
        using (var reopened = new CancellationTokenSource())
        {
            var early = session.KeepInTrayAsync(transition, reopened.Token);
            Check(!early.IsCompleted, "Closing during startup must await the first identity.");
            reopened.Cancel();
            try { await early; throw new InvalidOperationException("Reopening did not cancel the close."); }
            catch (OperationCanceledException) when (reopened.IsCancellationRequested) { }
        }

        var startup = Close();
        await transition.WaitAsync(limit.Token);
        session.OnIdentityChanged(true);
        var restoring = Close();
        Check(!startup.IsCompleted && !restoring.IsCompleted, "Cannot exit while restoring provider settings.");
        Check(saved.AvailableLimits(new(0, 40, 4)) == null && saved.AvailableLimits(new(4, 0, 4)) == null,
            "Insufficient RAM or disk must block registration.");
        Check(Enable(), "The verified account must retain its saved choice.");
        transition.Release();
        Check(await startup && await restoring && await Close(), "An idle or reconnecting provider must stay in the tray.");
        Check(saved.AvailableLimits(new(3, 32, 2)) is { RamGiB: 3, CacheGiB: 32, Threads: 2 },
            "Recovered capacity must still respect the saved resource limits.");

        await transition.WaitAsync(limit.Token);
        var pausing = Close();
        Check(!pausing.IsCompleted, "A pending explicit pause must finish before the close decision.");
        session.Pause();
        transition.Release();
        Check(!await pausing && !await Close(), "A paused account must exit.");
        Check((saved with { Enabled = false }).AvailableLimits(new(8, 64, 4)) is { Enabled: false },
            "Private work must respect local resource limits without re-enabling public sharing.");
        session.OnIdentityChanged(true);
        Check(!await Close(), "Another account must opt in separately.");
        session.OnIdentityChanged(false);
        var signedOut = Close();
        Check(signedOut.IsCompletedSuccessfully && !await signedOut, "Signed-out users must exit without delay.");
        Console.WriteLine("PASS tray: startup, reopen, restore, low capacity, explicit pause, switch and sign-out.");
    }
}
