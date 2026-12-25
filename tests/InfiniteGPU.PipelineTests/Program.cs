using InfiniteGPU.Compute.Hub;

if (args is ["cache"])
{
    await PipelineCacheTests.RunAsync();
    return;
}

if (args is ["plan"])
{
    PlacementTests.Run();
    DevicePlacementTests.Run();
    return;
}

if (args is ["graph", var repo, var graphRevision, var graph, var outputGraph])
{
    using var client = new HubClient();
    var imported = await client.DownloadGraphAsync(repo, graphRevision, graph, outputGraph, int.MaxValue, CancellationToken.None);
    Console.WriteLine($"{imported.Repository}@{imported.Revision} {imported.File} {imported.Bytes} {imported.Digest}");
    return;
}

if (args is ["range", var modelName, var commit, var directory, var first, var count])
{
    using var client = new HubClient();
    using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(45));
    var policy = new HubReadPolicy();
    var revision = await client.InspectAsync(modelName, commit, stop.Token, policy);
    revision = await client.MeasureAsync(revision, policy, stop.Token);
    var range = new InfiniteGPU.Compute.Planning.LayerRange(int.Parse(first), int.Parse(count));
    Directory.CreateDirectory(directory);
    long downloaded = await client.DownloadStageAsync(revision, range, policy, directory, stop.Token);
    var archive = new InfiniteGPU.Compute.Models.SafeTensorArchive(directory);
    if (archive.Tensors.Any(t => !revision.Network!.Includes(t.Name, range))) throw new InvalidDataException("Foreign tensor.");
    Console.WriteLine($"{archive.Tensors.Count} tensors, {downloaded:N0} bytes from {revision.Bytes:N0} bytes.");
    return;
}

if (args is ["catalog"])
{
    CatalogTests.Run();
    return;
}

if (args is not [var operation, var output, .. var models] || operation is not ("probe" or "fetch") || models.Length < 1)
    throw new ArgumentException("Expected catalog or probe|fetch destination owner/model…");
using var hub = new HubClient();
using var stopTests = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stopTests.Cancel(); };
var ct = stopTests.Token;
foreach (var entry in models)
{
    ct.ThrowIfCancellationRequested();
    var model = entry.Split('@');
    try
    {
        var bundle = await hub.InspectAsync(model[0], model.Length == 1 ? null : model[1], ct);
        Console.WriteLine($"{bundle.Repository}@{bundle.Revision} {bundle.Tag} {bundle.Architecture} {bundle.License} {bundle.Bytes:N0} bytes");
        if (operation != "fetch") continue;
        var root = Directory.CreateDirectory(Path.Combine(output, bundle.Repository.Replace('/', '_'), bundle.Revision));
        await Parallel.ForEachAsync(bundle.Files, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 },
            async (file, token) =>
            {
                var target = Path.Combine(root.FullName, file.Name);
                if (File.Exists(target) && new FileInfo(target).Length == file.Bytes)
                {
                    if (file.Digest == null) return;
                    await using var cached = File.OpenRead(target);
                    var digest = await System.Security.Cryptography.SHA256.HashDataAsync(cached, token);
                    if (Convert.ToHexString(digest).Equals(file.Digest, StringComparison.OrdinalIgnoreCase)) return;
                    throw new InvalidDataException("Incorrect cached checkpoint digest.");
                }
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
