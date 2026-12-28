using InfiniteGPU.Installer.Infrastructure;

internal static class NoticeChecks
{
    internal static void Run(string root)
    {
        string publish = Path.Combine(root, "notice-fixture");
        string cache = Path.Combine(root, "NuGet cache");
        string source = Directory.CreateDirectory(Path.Combine(cache, "sample.dependency", "1.2.3")).FullName;
        File.WriteAllText(Path.Combine(source, "sample.dependency.nuspec"), """
            <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
              <metadata>
                <id>Sample.Dependency</id>
                <version>1.2.3</version>
                <authors>Example Author</authors>
                <license type="file">terms.md</license>
                <repository type="git" url="https://example.org/repository" commit="abc" />
              </metadata>
            </package>
            """);
        File.WriteAllText(Path.Combine(source, "terms.md"), "Package terms");
        File.WriteAllText(Path.Combine(source, "Third-Party-Notices.txt"), "Third-party terms");
        Directory.CreateDirectory(Path.Combine(source, "tools"));
        File.WriteAllText(Path.Combine(source, "tools", "Third-Party-Notices.txt"), "Additional tool notices");
        Directory.CreateDirectory(Path.Combine(publish, "Training"));
        Directory.CreateDirectory(Path.Combine(publish, "Language"));
        File.WriteAllText(Path.Combine(publish, "InfiniteGPU.Desktop.exe"), "Test-only name");
        string application = Path.Combine(publish, "InfiniteGPU.Desktop.deps.json");
        File.WriteAllText(application, """{"libraries":{"Sample.Dependency/1.2.3":{"type":"package"}}}""");
        File.WriteAllText(Path.Combine(publish, @"Training\InfiniteGPU.Training.Worker.deps.json"),
            """{"libraries":{"Sample.Dependency/1.2.3":{"type":"package"},"Ignored/1.2.3":{"type":"project"}}}""");
        File.WriteAllText(Path.Combine(publish, @"Language\InfiniteGPU.Node.deps.json"),
            """{"libraries":{"runtimepack.Sample.Dependency/1.2.3":{"type":"runtimepack"}}}""");
        string notices = Path.Combine(publish, "ThirdPartyNotices");
        if (ThirdPartyNotices.Collect(publish, cache) != 1 ||
            !File.ReadAllText(Path.Combine(notices, "Index.txt")).Contains("Example Author", StringComparison.Ordinal) ||
            !File.Exists(Path.Combine(notices, "NativeComponents.txt")) ||
            !File.Exists(Path.Combine(notices, "COPYING.LGPLv2.1")) ||
            !File.Exists(Path.Combine(notices, "LICENSE-usrsctp.txt")) ||
            !File.Exists(Path.Combine(notices, "LICENSE-Protobuf.txt")) ||
            !File.Exists(Path.Combine(notices, "LICENSE-MIT.txt")) ||
            File.ReadAllText(Path.Combine(notices, "Sample.Dependency.1.2.3", "terms.md")) != "Package terms" ||
            File.ReadAllText(Path.Combine(notices, "Sample.Dependency.1.2.3", "tools", "Third-Party-Notices.txt")) != "Additional tool notices" ||
            File.ReadAllText(Path.Combine(notices, "Sample.Dependency.1.2.3", "Third-Party-Notices.txt")) != "Third-party terms")
            throw new InvalidDataException("Incomplete third-party notices.");
        Directory.Move(notices, Path.Combine(root, "saved-notices"));
        string inference = Path.Combine(publish, "InfiniteGPU.Inference.Worker");
        File.WriteAllText(inference + ".exe", "Test-only name");
        try
        {
            ThirdPartyNotices.Collect(publish, cache);
            throw new InvalidDataException("A worker without a dependency manifest was ignored.");
        }
        catch (FileNotFoundException) when (!Directory.Exists(notices)) { }
        string second = Directory.CreateDirectory(Path.Combine(cache, "inference.dependency", "2.0.0")).FullName;
        File.WriteAllText(Path.Combine(second, "inference.dependency.nuspec"),
            "<package><metadata><id>Inference.Dependency</id><version>2.0.0</version></metadata></package>");
        File.WriteAllText(inference + ".deps.json",
            """{"libraries":{"Inference.Dependency/2.0.0":{"type":"package"}}}""");
        if (ThirdPartyNotices.Collect(publish, cache) != 2 ||
            !File.ReadAllText(Path.Combine(notices, "Index.txt")).Contains("Inference.Dependency/2.0.0", StringComparison.Ordinal))
            throw new InvalidDataException("An isolated inference dependency was omitted.");
        Directory.Move(notices, Path.Combine(root, "saved-worker-notices"));
        string python = Path.Combine(Directory.CreateDirectory(Path.Combine(publish, "Python")).FullName,
            "InfiniteGPU.Python.Worker");
        File.WriteAllText(python + ".exe", "Test-only name");
        try
        {
            ThirdPartyNotices.Collect(publish, cache);
            throw new InvalidDataException("A Python worker without a dependency manifest was ignored.");
        }
        catch (FileNotFoundException) when (!Directory.Exists(notices)) { }
        File.Copy(inference + ".deps.json", python + ".deps.json");
        if (ThirdPartyNotices.Collect(publish, cache) != 2)
            throw new InvalidDataException("The same dependency was counted twice across workers.");
        Directory.Move(notices, Path.Combine(root, "saved-python-notices"));
        File.WriteAllText(application, """{"libraries":{"../outside/1.2.3":{"type":"package"}}}""");
        try { ThirdPartyNotices.Collect(publish, cache); }
        catch (InvalidDataException) when (!Directory.Exists(notices)) { return; }
        throw new InvalidDataException("A dependency path escaped its cache.");
    }
}
