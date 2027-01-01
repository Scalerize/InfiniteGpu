using InfiniteGPU.Desktop.Services;

internal static class SignupLinkChecks
{
    internal static void Run()
    {
        var origin = new Uri("https://app.example.invalid/");
        var version = new Version(1, 2, 4, 0);
        const string prefix = "InfiniteGPU.Desktop-1.2.4.0-x64-";
        const string code = "0123456789abcdef0123456789abcdef";
        const string package = prefix + code + ".exe";
        foreach (var name in new[] { package, prefix + code + " (1).exe", prefix + code + " (42).exe" })
            if (InstallerAttribution.Code(name, version) != code) throw new Exception("Missing download code.");
        foreach (var name in new[] {
            null, "", prefix + code + ".msi", "InfiniteGPU.Desktop-1.2.4.0-x64.exe", package + ".exe", "../" + package,
            package.Replace("1.2.4", "1.2.3"), package.Replace("x64", "arm64"), prefix + code + "a.exe",
            prefix + code[..^1] + ".exe", prefix + code[..^1] + "z.exe", prefix + code + " (0).exe",
            prefix + code + " (x).exe", prefix + code + " (2) (3).exe", prefix + code + "#.exe",
        })
            if (InstallerAttribution.Code(name, version) != null) throw new Exception("Unexpected package accepted.");

        var now = DateTime.UtcNow;
        if (!InstallerAttribution.Fresh(now, now) || !InstallerAttribution.Fresh(now.AddHours(-23.99), now) ||
            InstallerAttribution.Fresh(now.AddHours(-24), now) || InstallerAttribution.Fresh(now.AddSeconds(1), now))
            throw new Exception("Invalid installation time window.");
        const string profile = @"C:\Users\User";
        if (!InstallerAttribution.InProfile(@"C:\Users\user\Downloads\", profile) ||
            InstallerAttribution.InProfile(@"C:\Users\User2\Downloads\", profile) ||
            InstallerAttribution.InProfile(@"C:\Users\User\..\Other\", profile) ||
            InstallerAttribution.InProfile("Downloads", profile) || InstallerAttribution.InProfile(profile, ""))
            throw new Exception("Invalid source profile.");

        if (BridgeOrigin.ResetDestination(new Uri("infinitegpu://signup/#" + code), origin) != null ||
            BridgeOrigin.ResetDestination(new Uri("infinitegpu://reset-password/?sample"), origin)?.AbsoluteUri !=
                origin + "reset-password#sample")
            throw new Exception("External links must remain limited to password resets.");

        var directory = Directory.CreateTempSubdirectory("InfiniteGPU-");
        var marker = Path.Combine(directory.FullName, "install-1.2.4.0.checked");
        try
        {
            Uri? Take(Func<Version, string?> read) => InstallerAttribution.Take(directory.FullName, origin, version, read);
            if (InstallerAttribution.Take(directory.FullName, new Uri("http://app.example.invalid"), version, _ => package) != null ||
                InstallerAttribution.FirstLaunch(directory.FullName, origin) != null || File.Exists(marker))
                throw new Exception("Attribution outside the installed desktop.");
            var reads = 0;
            var results = Enumerable.Range(0, 8).AsParallel().Select(_ => Take(v =>
            {
                Interlocked.Increment(ref reads);
                return v == version ? package : null;
            })).Where(u => u != null).ToList();
            if (reads != 1 || results.Single()?.AbsoluteUri != origin + "auth/register#" + code ||
                new FileInfo(marker).Length != 0 || directory.GetFiles().Length != 1)
                throw new Exception("Expected a single internal signup link and an empty marker.");
            File.Delete(marker);
            if (Take(_ => throw new UnauthorizedAccessException()) != null || Take(_ => package) != null)
                throw new Exception("Installer metadata failure should not trigger a retry.");
            File.Delete(marker);
            if (Take(_ => null) != null || Take(_ => package) != null)
                throw new Exception("Ordinary installation should not trigger attribution.");
        }
        finally
        {
            File.Delete(marker);
            directory.Delete();
        }
        Console.WriteLine("PASS Velopack download names and MSI rejection, 24-hour limit, profile, first launch and ordinary startup.");
    }
}
