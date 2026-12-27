using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Inference and differentiation share the same offline view of a pinned library.</summary>
internal static class LibrarySource
{
    private static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal static byte[] Request(object source, LibraryCall? call = null, object? training = null,
        object? constants = null) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, source, training,
            inputs = call?.Inputs, dimensions = call?.Dimensions, outputs = call?.Outputs,
            outputPaths = call?.OutputPaths, positional = call?.Positional, seed = call?.Seed,
            inputTree = call?.InputTree, relations = call?.Relations,
            constants = constants ?? call?.Constants
        }, Protocol);

    internal static void Write(string folder, CheckpointSnapshot snapshot, byte[] request, CancellationToken ct)
    {
        var source = Path.Combine(folder, "snapshot");
        snapshot.WriteLibraryFiles(source);
        snapshot.Processor?.WriteFiles(folder, ct);
        SnapshotShard.WriteHeaders(source, snapshot.Shards, ct);
        for (int i = 0; i < snapshot.Adapters.Count; i++)
        {
            var adapter = snapshot.Adapters[i];
            string path = Directory.CreateDirectory(Path.Combine(folder, AdapterFolder(i))).FullName;
            File.WriteAllBytes(Path.Combine(path, "adapter_config.json"), adapter.Configuration);
            SnapshotShard.WriteHeaders(path, new[] { adapter.Shard }, ct);
        }
        File.WriteAllBytes(Path.Combine(folder, "request.json"), request);
    }

    private static string AdapterFolder(int index) => FormattableString.Invariant($"adapter-{index:00000}");

    internal sealed record Header(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Component,
        string File, long Bytes,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CaptureStorage.SharedViews? SharedViews);

    internal static Header DescribeHeader(SnapshotShard shard) =>
        new(shard.Component, shard.Alias, shard.Bytes, shard.Storage?.SharedViewsFor(shard));

    internal static object Describe(CheckpointSnapshot snapshot, string? task, string? className,
        string? operation = null, object? processor = null) => new
    {
        kind = snapshot.Library, path = "snapshot", revision = snapshot.Revision,
        component = snapshot.Component?.Name, operation, task, className, processor,
        externalWeights = snapshot.Shards.Select(DescribeHeader),
        adapters = snapshot.Adapters.Count == 0 ? null : snapshot.Adapters.Select((adapter, index) => new
        {
            path = AdapterFolder(index), revision = adapter.Revision, scale = adapter.Scale,
            externalWeights = new[] { new { file = adapter.Shard.Alias, bytes = adapter.Shard.Bytes } }
        })
    };
}
