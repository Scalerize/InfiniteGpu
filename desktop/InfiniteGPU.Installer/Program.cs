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
    if (args is ["verify-velopack", "--source", var source, "--package", var path])
    {
        var image = new PackageSource().Read(source);
        VisualCppRuntime.Verify(image);
        using var archive = System.IO.Compression.ZipFile.OpenRead(path);
        foreach (var file in image.Files)
        {
            var name = "lib/app/" + file.Path.Replace('\\', '/');
            var entry = archive.GetEntry(name) ?? throw new InvalidDataException($"Missing {name}");
            using var stream = entry.Open();
            if (entry.Length != file.Size ||
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)) != file.Sha256)
                throw new InvalidDataException($"Package mismatch for {name}");
        }
        Console.WriteLine($"Verified {image.Files.Count} files in {path}.");
        return 0;
    }
    throw new ArgumentException("Expected notices, vc-runtime or verify-velopack.");
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
