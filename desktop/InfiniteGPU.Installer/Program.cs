using InfiniteGPU.Installer.Application;
using InfiniteGPU.Installer.Infrastructure;

try
{
    if (args is ["vc-runtime", "--source", var publication, ..] &&
        (args.Length == 3 || args is [_, _, _, "--archive", _]))
    {
        await VisualCppPackage.StageAsync(publication, args.Length == 5 ? args[4] : null);
        Console.WriteLine("Verified and staged the Microsoft Visual C++ x64 runtime and redistribution notice.");
        return 0;
    }
    if (args is ["notices", "--source", var publish, "--packages", var cache])
    {
        int count = ThirdPartyNotices.Collect(Path.GetFullPath(publish), Path.GetFullPath(cache));
        Console.WriteLine($"Collected license metadata and bundled notices for {count} packages.");
        return 0;
    }
    var command = PackageCommand.Parse(args);
    var service = new InstallerService(new PackageSource(), new WindowsPackage());
    Console.WriteLine(command.Build
        ? service.Build(command.Source, command.Destination, command.Previous)
        : service.Verify(command.Source, command.Destination, command.Previous));
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

internal sealed record PackageCommand(bool Build, string Source, string Destination, string? Previous)
{
    public static PackageCommand Parse(string[] args)
    {
        const string usage = "Expected build --source <publish> --output <new directory> [--previous <old.msi>] " +
                             "or verify --source <publish> --package <new.msi> [--previous <old.msi>].";
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitOperatingSystem)
            throw new PlatformNotSupportedException("The MSI builder requires Windows x64.");
        if (args.Length is not (5 or 7) || args[0] is not ("build" or "verify"))
            throw new ArgumentException(usage);
        bool build = args[0] == "build";
        string destination = build ? "--output" : "--package";
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 1; i < args.Length; i += 2)
        {
            if (args[i] is not ("--source" or "--previous") && args[i] != destination ||
                string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                !options.TryAdd(args[i], Path.GetFullPath(args[i + 1])))
                throw new ArgumentException(usage);
        }
        if (!options.TryGetValue("--source", out var source) || !options.TryGetValue(destination, out var output))
            throw new ArgumentException(usage);
        return new PackageCommand(build, source, output, options.GetValueOrDefault("--previous"));
    }
}
