using System.Security.Cryptography;
using InfiniteGPU.Desktop.Services.Updates;
using InfiniteGPU.Installer.Domain;

namespace InfiniteGPU.RollbackCheck;

// Only synthetic data and embedded public resources. Never open an MSI, the
// registry, the installation tree or an actual user's sharing preferences.
internal static class GuardChecks
{
    internal static int Run()
    {
        var old = new Version(2, 0, 0, 0);
        Product.ValidateVersion(new Version(2, 0, 1, 0), old);
        Reject<InvalidDataException>(() => Product.ValidateVersion(new Version(2, 0, 0, 1), old));
        Reject<CryptographicException>(() => ReleaseManifest.Verify("{}"u8,
            new byte[ReleaseManifest.SignatureBytes], ReleaseManifest.EmbeddedKey(), old));

        string name = new string('A', 64) + ".json";
        byte[] source = """{"ConsentVersion":2,"Enabled":true,"Direct":false}"""u8.ToArray();
        var preferences = new PreferenceSnapshot([new(name, source)]);
        preferences.VerifyUnchanged(new PreferenceSnapshot([new(name, source.ToArray())]));
        Reject<InvalidDataException>(() => new PreferenceSnapshot([]));
        Reject<InvalidDataException>(() => new PreferenceSnapshot([new("invalid.json", source)]));
        Reject<InvalidDataException>(() => new PreferenceSnapshot([new(name,
            """{"ConsentVersion":1,"Enabled":true,"Direct":false}"""u8.ToArray())]));
        // Even a semantically harmless extra byte invalidates the rollback.
        Reject<InvalidDataException>(() => preferences.VerifyUnchanged(
            new PreferenceSnapshot([new(name, [..source, (byte)' '])])));
        Reject<InvalidDataException>(() => preferences.VerifyUnchanged(
            new PreferenceSnapshot([new(new string('B', 64) + ".json", source)])));

        var original = new ImageProof("2.0.0.0", "msi-before", 10, 4, 8, "before");
        var upgraded = new ImageProof("2.0.1.0", "msi-after", 13, 4, 12, "after");
        var proof = new Report
        {
            BeginCode = 0, InstallCode = 0, RollbackCode = 0, Before = original,
            Candidate = upgraded, After = original, HealthCheckRejected = true,
            SharingProfiles = 1, PreferencesRestored = true, RegistrationRestored = true
        };
        if (!proof.Passed) throw new InvalidDataException("Expected successful synthetic report.");
        proof.After = original with { TreeSha256 = "changed" };
        RejectPass(proof);
        proof.After = original;
        proof.Candidate = original;
        RejectPass(proof);
        proof.Candidate = upgraded;
        proof.PreferencesRestored = false;
        RejectPass(proof);
        proof.PreferencesRestored = true;
        proof.RollbackCode = 1603;
        RejectPass(proof);
        Console.WriteLine("OK synthetic guards only. No installation or rollback attempted.");
        return 0;
    }

    private static void RejectPass(Report report)
    {
        if (report.Passed) throw new InvalidDataException("Incomplete restoration passed.");
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidDataException("An invalid synthetic fixture was accepted.");
    }
}
