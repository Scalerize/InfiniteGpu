using System.Text.Json;
using InfiniteGPU.Desktop.Services.Updates;

namespace InfiniteGPU.RollbackCheck;

internal sealed class Report
{
    public DateTime StartedUtc { get; } = DateTime.UtcNow;
    public string Stage { get; set; } = "guest";
    public string? ErrorType { get; set; }
    public uint? BeginCode { get; set; }
    public uint? InstallCode { get; set; }
    public uint? RollbackCode { get; set; }
    public ImageProof? Before { get; set; }
    public ImageProof? Candidate { get; set; }
    public ImageProof? After { get; set; }
    public int SharingProfiles { get; set; }
    public bool HealthCheckRejected { get; set; }
    public bool PreferencesRestored { get; set; }
    public bool RegistrationRestored { get; set; }
    public bool Passed => ErrorType is null && BeginCode == 0 && InstallCode == 0 && RollbackCode == 0 &&
        Before != null && Candidate != null && Candidate.TreeSha256 != Before.TreeSha256 &&
        After == Before && HealthCheckRejected &&
        SharingProfiles > 0 && PreferencesRestored && RegistrationRestored;
}

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args is ["--verify-guards"]) return GuardChecks.Run();
        if (args is not ["--rollback-in-disposable-vm", "--from", var baseline, "--to", var upgrade])
        {
            Console.Error.WriteLine("Disposable Windows guest only. See tests/MultiPlatform/Windows/README.md.");
            return 2;
        }
        var proof = new Report();
        try
        {
            DisposableGuest.Require();
            using var gate = new Mutex(true, UpdateHandoff.InstallGate, out bool created);
            if (!created) throw new InvalidOperationException("Another installer owns the desktop gate.");
            try { Inspect(baseline, upgrade, proof); }
            finally { gate.ReleaseMutex(); }
        }
        catch (Exception error)
        {
            // Neither paths nor preference, device or account information belong in evidence.
            proof.ErrorType = error.GetType().Name;
        }
        Console.WriteLine(JsonSerializer.Serialize(proof));
        return proof.Passed ? 0 : 1;
    }

    private static void Inspect(string baseline, string upgrade, Report proof)
    {
        proof.Stage = "signed-packages";
        using var original = new ReleaseImage(baseline, new Version(0, 0, 0, 0));
        if (original.Version != new Version(2, 0, 0, 0)) throw new InvalidDataException("Expected 2.0.0.0.");
        using var candidate = new ReleaseImage(upgrade, original.Version);

        proof.Stage = "baseline";
        DisposableGuest.RequireIdle();
        WindowsTransaction.RequireOnly(original, candidate);
        proof.Before = original.VerifyInstalled();
        var preferences = new PreferenceSnapshot();
        proof.SharingProfiles = preferences.Count;

        proof.Stage = "transaction";
        DisposableGuest.Require();
        DisposableGuest.RequireIdle();
        WindowsTransaction.RequireOnly(original, candidate);
        try { WindowsTransaction.Exercise(original, candidate, preferences, proof); }
        finally
        {
            // Also gather restoration evidence when the installer or candidate
            // verification failed. Such a failure cannot be reported as a pass.
            if (proof.BeginCode == 0)
            {
                proof.Stage = "restoration";
                WindowsTransaction.RequireOnly(original, candidate);
                proof.RegistrationRestored = true;
                preferences.VerifyUnchanged();
                proof.PreferencesRestored = true;
                proof.After = original.VerifyInstalled();
                proof.Stage = "comparison";
            }
        }
        if (proof.Passed) proof.Stage = "complete";
    }
}
