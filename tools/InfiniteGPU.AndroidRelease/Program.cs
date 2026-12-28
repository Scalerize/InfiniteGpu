using InfiniteGPU.AndroidRelease;

if (args is [] or ["--help"])
{
    Console.WriteLine("""
        prepare --root <staging> --apk <input.apk> --version <2.0.0.0> --version-name <2.0.0>
                --version-code <positive> --previous-version-code <highest-used-or-zero>
                --certificate-sha256 <public-app-signing-certificate-digest> --build-tools <directory>
        verify-apk     --root <staging> --version <2.0.0.0> --origin <https://site>
        verify-release --root <staging> --version <2.0.0.0> --origin <https://site>
        """);
    return args.Length == 0 ? 2 : 0;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    var config = ReleaseSettings.Load();
    var command = ReleaseCommand.Parse(args);
    AndroidManifest manifest;
    if (command.Prepare is { } input)
    {
        var sdk = new AndroidSdk(input.BuildTools, config);
        manifest = await AndroidChannel.PrepareAsync(command.Root, command.Version, input, sdk.InspectAsync, stop.Token);
        Console.WriteLine("Local files prepared. No upload performed.");
    }
    else
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        stop.CancelAfter(TimeSpan.FromSeconds(config.DownloadTimeoutSeconds));
        manifest = await AndroidChannel.VerifyPublicAsync(command.Root, command.Version, command.Origin!,
            command.IncludeManifest, http, stop.Token);
        Console.WriteLine(command.IncludeManifest ? "Public APK and android.json verified." : "Public APK verified.");
    }
    Console.WriteLine($"{manifest.FileName}  {manifest.Size} bytes  SHA-256 {manifest.Sha256}");
    return 0;
}
catch (ReleaseFailure failure)
{
    Console.Error.WriteLine(failure.Message);
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("The operation was canceled or timed out.");
}
catch (Exception error)
{
    // Paths, environment values and raw tool output do not belong in build logs.
    Console.Error.WriteLine($"Release check failed ({error.GetType().Name}).");
}
return 1;
