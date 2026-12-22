namespace InfiniteGPU.Updater;

internal enum Outcome { Updated, Restored, Canceled, Reboot, Unknown }

internal readonly record struct Installation(uint? ExitCode, int? LaunchError)
{
    internal Outcome Confirm(Func<bool> targetInstalled, Func<bool> previousInstalled, Func<bool> wait)
    {
        if (ExitCode is 1641 or 3010) return Outcome.Reboot;
        if (targetInstalled()) return Outcome.Updated;

        // A shell handler can return success before Windows Installer commits, or
        // provide no process handle. Never restart the old executable during this gap.
        if (LaunchError == null && ExitCode is null or 0)
        {
            while (wait())
                if (targetInstalled()) return Outcome.Updated;
            return Outcome.Unknown;
        }

        if (!previousInstalled()) return Outcome.Unknown;
        return ExitCode == 1602 || LaunchError is unchecked((int)0x800704C7) or unchecked((int)0x80070642)
            ? Outcome.Canceled : Outcome.Restored;
    }

    internal void Record(string folder, Version from, Version to, Outcome result, long elapsedMs)
    {
        // Keep only the most recent attempt. Never store command lines, paths or exception text.
        string? temporary = null;
        try
        {
            if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) return;
            var path = Path.Combine(folder, "last-update.log");
            var staging = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporary = staging;
                using var output = new StreamWriter(stream);
                var hresult = LaunchError is int hr ? $"0x{hr:X8}" : "none";
                output.WriteLine(FormattableString.Invariant(
                    $"{DateTime.UtcNow:O} from={from} to={to} result={result} launchHr={hresult} exit={ExitCode?.ToString() ?? "none"} elapsedMs={elapsedMs}"));
            }
            File.Move(staging, path, overwrite: true);
            temporary = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally
        {
            if (temporary != null)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
