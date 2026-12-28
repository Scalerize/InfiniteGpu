using System.Diagnostics;
using System.Security.Cryptography;
using InfiniteGPU.AndroidRelease;

internal static class SdkFixture
{
    internal static async Task<string> RunAsync(string directory, string tools, string platform, CancellationToken ct)
    {
        var sdk = new AndroidSdk(Path.GetFullPath(tools), ReleaseSettings.Load());
        var aapt = Path.Combine(Path.GetFullPath(tools), OperatingSystem.IsWindows() ? "aapt.exe" : "aapt");
        var jar = Path.Combine(Path.GetFullPath(tools), "lib", "apksigner.jar");
        var password = RandomNumberGenerator.GetHexString(48);
        const string variable = "INFINITEGPU_DISPOSABLE_FIXTURE";
        const string alias = "fixture";
        const string keystore = "fixture.p12";
        await Run("keytool", ["-genkeypair", "-alias", alias, "-dname", "CN=Release Test", "-keyalg", "RSA",
            "-validity", "1", "-storetype", "PKCS12", "-keystore", keystore, "-storepass:env", variable]);
        await Run("keytool", ["-exportcert", "-alias", alias, "-keystore", keystore, "-storepass:env", variable,
            "-file", "fixture.der"]);
        var certificate = await File.ReadAllBytesAsync(Path.Combine(directory, "fixture.der"), ct);
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(certificate));
        var root = Path.Combine(directory, "real-sdk");
        var version = new Version(2, 0, 0, 0);

        foreach (bool debug in new[] { true, false })
        {
            string manifest = $"""
                <manifest xmlns:android="http://schemas.android.com/apk/res/android" package="com.scalerize.infinitegpu"
                  android:versionCode="42" android:versionName="2.0.0">
                  <uses-sdk android:minSdkVersion="24" android:targetSdkVersion="35" />
                  <application android:hasCode="false" android:debuggable="{(debug ? "true" : "false")}" />
                </manifest>
                """;
            await File.WriteAllTextAsync(Path.Combine(directory, "AndroidManifest.xml"), manifest, ct);
            await Run(aapt, ["package", "-f", "-M", "AndroidManifest.xml", "-I", Path.GetFullPath(platform),
                "-F", "unsigned.apk"]);
            await Run("java", ["-jar", jar, "sign", "--ks", keystore, "--ks-pass", $"env:{variable}",
                "--out", "signed.apk", "unsigned.apk"]);
            var input = new SignedPackage(Path.Combine(directory, "signed.apk"), "2.0.0", 42, 41, fingerprint, tools);
            if (debug)
            {
                await ExpectFailure(input);
                continue;
            }
            await ExpectFailure(input with { Apk = Path.Combine(directory, "unsigned.apk") });
            await ExpectFailure(input with { CertificateSha256 = new string('0', 64) });
            var result = await AndroidChannel.PrepareAsync(root, version, input, sdk.InspectAsync, ct);
            if (result.Size != new FileInfo(input.Apk).Length) throw new InvalidOperationException("Bad fixture size.");
            await using var file = new FileStream(input.Apk, FileMode.Append, FileAccess.Write, FileShare.None);
            await file.WriteAsync("corruption"u8.ToArray(), ct);
            await file.DisposeAsync();
            await ExpectFailure(input, "tampered");
        }
        Console.WriteLine("OK Android SDK fixture, signing certificate, unsigned, debug and tampered APK refusals.");
        return Path.Combine(root, "releases", "stable");

        async Task ExpectFailure(SignedPackage input, string staging = "rejected")
        {
            try { await AndroidChannel.PrepareAsync(Path.Combine(directory, staging), version, input, sdk.InspectAsync, ct); }
            catch (ReleaseFailure) { return; }
            throw new InvalidOperationException("SDK accepted an invalid APK.");
        }

        async Task Run(string tool, string[] arguments)
        {
            var start = new ProcessStartInfo(tool)
            {
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            start.Environment[variable] = password;
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start test tool.");
            process.StandardInput.Close();
            try
            {
                await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct),
                    process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct), process.WaitForExitAsync(ct));
                if (process.ExitCode != 0) throw new InvalidOperationException($"Failed SDK fixture step {arguments[0]}.");
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
        }
    }
}
