using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

internal static partial class MixedPrecisionChecks
{
    // Use the ordinary pinned HTTP range path even when a complete local copy would exceed the test machine.
    private static async Task FetchBlockAsync(string repository, string snapshot, string pattern, int block, string output)
    {
        string revision = new DirectoryInfo(snapshot).Name;
        if (!HubRevision.ValidName(repository) || !HubRevision.ValidCommit(revision))
            throw new InvalidDataException("A pinned public snapshot is required.");
        using var description = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(snapshot, "config.json")));
        var tensors = Headers(snapshot, pattern).Select(t => t with { File = Path.GetFileName(t.File) }).ToArray();
        var binding = TensorSchema.Bind(description.RootElement, tensors);
        var range = new LayerRange(block, 1);
        range.Validate(binding.Network.Blocks);
        var files = tensors.GroupBy(t => t.File)
            .Select(g => new PipelineFile(g.Key, g.Key, g.Max(t => t.Offset + t.Length), null)).ToArray();
        var bundle = new PipelineBundle(repository, revision, "text-generation", binding.Program.Implementation, "", files)
            { Network = binding.Network, Program = binding.Program, Index = tensors };
        var requested = tensors.Where(t => binding.Network.Includes(t.Name, range)).ToArray();
        var destination = Directory.CreateDirectory(output);
        Console.WriteLine($"Requesting block {block}, {requested.Length} tensors, {requested.Sum(t => t.Length)} bytes.");
        using var hub = new HubClient();
        var start = Stopwatch.GetTimestamp();
        long bytes = await hub.DownloadStageAsync(bundle, range, new HubReadPolicy(), destination.FullName, default);
        var assigned = new SafeTensorArchive(destination.FullName);
        if (bytes != requested.Sum(t => t.Length) || assigned.Tensors.Count != requested.Length ||
            requested.Any(t => assigned.Resolve(t.Name).Length != t.Length))
            throw new InvalidDataException("Downloaded block differs from header.");
        File.WriteAllBytes(Path.Combine(destination.FullName, "config.json"),
            binding.ResolvedConfig ?? JsonSerializer.SerializeToUtf8Bytes(description.RootElement));
        Console.WriteLine($"Received {bytes} tensor bytes in {Stopwatch.GetElapsedTime(start).TotalSeconds:F2}s.");
    }
}
