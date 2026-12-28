using System.Diagnostics;
using InfiniteGPU.Installer.Application;
using InfiniteGPU.Installer.Domain;
using InfiniteGPU.Installer.Infrastructure;

/// <summary>Exercise the verified MSI payload without registering the product or starting the user's desktop client.</summary>
internal static class ReleaseImageChecks
{
    internal static async Task Run(string publish, string msi, string bridge, string? bert)
    {
        var probe = Path.GetFullPath(Path.Combine("tests", "InfiniteGPU.PartitionTests", "Test-PublishedInference.ps1"));
        bridge = Path.GetFullPath(bridge);
        if (!File.Exists(probe) || !File.Exists(bridge) ||
            !string.Equals(Path.GetFileName(bridge), "InfiniteGPU.PythonBridgeTests.exe", StringComparison.OrdinalIgnoreCase) ||
            bert != null && !File.Exists(bert))
            throw new FileNotFoundException("Run from the repository root with the desktop test binaries and optional BERT model.");
        using var scratch = new Workspace();
        string root = Directory.CreateDirectory(Path.Combine(scratch.Root, "Banc vérifié")).FullName;
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var verifier = new InstallerService(new PackageSource(), new WindowsPackage(Materialize));
        var path = Path.GetFullPath(msi);
        Console.WriteLine(verifier.Verify(Path.GetFullPath(publish), path, null));
        RestrictedSessionChecks.Run(path);
        var layout = new PackageSource().Read(root);
        if (layout.Files.Count != index.Count ||
            layout.Files.Any(file => !index.TryGetValue(file.Path, out string? hash) || hash != file.Sha256))
            throw new InvalidDataException("A verified file changed during reconstruction.");
        Console.WriteLine($"Verified MSI image, {index.Count} files, {layout.Files.Sum(f => (long)f.Size)} bytes.");
        await Probe(bridge, ["--packaged", root]);
        var arguments = new List<string> { "-NoProfile", "-File", probe, "-PublishDirectory", root };
        if (bert != null) arguments.AddRange(["-BertPath", Path.GetFullPath(bert)]);
        await Probe("pwsh.exe", arguments);

        void Materialize(Payload payload, Stream verified)
        {
            string target = Path.GetFullPath(payload.Path, root);
            if (Path.IsPathRooted(payload.Path) ||
                !target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !index.TryAdd(payload.Path, payload.Sha256))
                throw new InvalidDataException("Invalid package path.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
            verified.CopyTo(file);
        }
    }

    private static async Task Probe(string executable, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The image probe could not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException("The MSI image probe timed out.");
        }
        if (process.ExitCode != 0) throw new InvalidDataException($"The image probe returned {process.ExitCode}.");
    }
}
