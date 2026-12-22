using InfiniteGPU.Compute.Hub;

if (args is ["catalog"])
{
    CatalogTests.Run();
    return;
}

if (args is not [var operation, var output, .. var models] || operation is not ("probe" or "fetch") || models.Length < 1)
    throw new ArgumentException("Expected catalog or probe|fetch destination owner/model…");
using var hub = new HubClient();
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(45));
var ct = timeout.Token;
foreach (var entry in models)
{
    var model = entry.Split('@');
    try
    {
        var bundle = await hub.InspectAsync(model[0], model.Length == 1 ? null : model[1], ct);
        Console.WriteLine($"{bundle.Repository}@{bundle.Revision} {bundle.Tag} {bundle.Architecture} {bundle.License} {bundle.Bytes:N0} bytes");
        if (operation != "fetch") continue;
        if (bundle.Bytes > 2L << 30) throw new InvalidOperationException("Local smoke models are limited to 2 GiB.");
        var root = Directory.CreateDirectory(Path.Combine(output, bundle.Repository.Replace('/', '_'), bundle.Revision));
        await Parallel.ForEachAsync(bundle.Files, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 },
            async (file, token) =>
            {
                var target = Path.Combine(root.FullName, file.Name);
                if (File.Exists(target) && new FileInfo(target).Length == file.Bytes) return;
                var temporary = target + "." + Guid.NewGuid().ToString("N");
                try
                {
                    await hub.DownloadAsync(bundle, file, temporary, token);
                    File.Move(temporary, target, true);
                }
                finally { File.Delete(temporary); }
            });
        Console.WriteLine($"Ready {bundle.Repository} ({bundle.Files.Count} files).");
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"{entry} {e.GetType().Name}: {e.Message}");
        Environment.ExitCode = 1;
    }
}
