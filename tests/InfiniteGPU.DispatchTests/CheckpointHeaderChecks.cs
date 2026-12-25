using System.Text.Json;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.DispatchTests;

internal static class CheckpointHeaderChecks
{
    internal static void Run()
    {
        const string model = "renamed/repository/folder/tree/other", file = "flax_model.msgpack";
        const string revision = "da63819a40c06d52d67b56b77a391aa257c48f15";
        using var cache = new PipelineMetadataCache(Options.Create(new PipelineMetadataOptions()));
        byte[] directory = Enumerable.Range(0, 400).Select(i => (byte)i).ToArray();
        var descriptor = new { Remote = file, Name = file, Bytes = 20000, CheckpointHeader = directory };
        var source = JsonSerializer.Deserialize<PipelineFile>(JsonSerializer.Serialize(descriptor))!;
        var catalog = new PipelineBundle(model, revision, "text-generation", "decoder", "", [source]);
        string uri = catalog.CacheKey;
        Require(cache.CheckpointHeaders(uri) == null, "Unknown revision.");
        cache.Remember(model, null, catalog.ForCatalog());
        var headers = cache.CheckpointHeaders(uri)!;
        Require(headers[file].SequenceEqual(directory), "Header lookup.");
        Require(cache.CheckpointHeaders(uri.Replace(revision, "main")) == null &&
            cache.CheckpointHeaders(uri.Replace("huggingface.co", "other.test")) == null &&
            cache.CheckpointHeaders(uri.Replace(model, "other/repository")) == null, "Wrong origin or revision.");
        var spec = new PipelineJob(model, revision, catalog.Tag, catalog.Bytes, [], [], 4, PipelineBundle.Runtime,
            new PipelineRuntimeLimits { MaxRequestMiB = 1 });
        var request = new PipelineParameters(spec, new() { ["text"] = JsonSerializer.SerializeToElement("Hello") });
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string parameters = JsonSerializer.Serialize(request, options);
        string delivered = DispatchStore.AttachCheckpointHeaders(parameters, uri, headers);
        var replay = JsonSerializer.Deserialize<PipelineParameters>(delivered, options)!;
        Require(!parameters.Contains("checkpointHeaders") && replay.Pipeline.CheckpointHeaders![file].SequenceEqual(directory) &&
            replay.Inputs["text"].GetString() == "Hello", "Assignment round trip.");
        Require(DispatchStore.AttachCheckpointHeaders(parameters, uri.Replace(revision, "main"), headers) == parameters,
            "Wrong assignment revision.");
        var assembly = JsonSerializer.Serialize(request with { Assembly = [] }, options);
        Require(DispatchStore.AttachCheckpointHeaders(assembly, uri, headers) == assembly, "Unneeded assembly header.");
        var oversized = new Dictionary<string, byte[]> { [file] = new byte[800 << 10] };
        Require(DispatchStore.AttachCheckpointHeaders(parameters, uri, oversized) == parameters, "Base64 wire size.");
        Console.WriteLine($"PASS pinned Flax dispatch headers, +{delivered.Length - parameters.Length} characters, " +
            "assignment only, pinned lookup, escaped wire limit and cache miss");
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }
}
