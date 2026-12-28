using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class LocalModuleBundle
{
    internal ReadOnlyMemory<byte> SourceBytes => _files["model.py"];
    internal byte[] RequestBytes => _files["request.json"];

    /// <summary>Only the native host can supply a pinned revision and aliases, after the
    /// user has approved both the source bytes and the selected public checkpoint.</summary>
    internal LocalModuleBundle WithExternalState(CheckpointSnapshot snapshot)
    {
        if (Dynamic || Gradients && !RequiresCheckpoint || _request.Source.Weights != null || snapshot.Library != "module" ||
            snapshot.MetadataFiles is not { Count: 1 } || !snapshot.MetadataFiles.TryGetValue("module", out var code) ||
            !SourceBytes.Span.SequenceEqual(code) || !HubRevision.ValidCommit(snapshot.Revision) ||
            snapshot.Shards.Count == 0 || snapshot.Adapters.Count != 0 ||
            snapshot.Shards.Where((s, i) => s.Alias != FormattableString.Invariant($"state-{i:00000}.safetensors")).Any())
            throw Invalid();

        var request = JsonNode.Parse(WithoutBom(_files["request.json"])) as JsonObject ?? throw Invalid();
        if (request["source"] is not JsonObject source ||
            source.Any(p => p.Key is not ("kind" or "path" or "entry"))) throw Invalid();
        source.Add("revision", snapshot.Revision);
        source.Add("externalWeights", JsonSerializer.SerializeToNode(
            snapshot.Shards.Select(LibrarySource.DescribeHeader), Json));
        var input = new Dictionary<string, byte[]>(_files, StringComparer.Ordinal)
        {
            ["request.json"] = JsonSerializer.SerializeToUtf8Bytes(request, Json)
        };
        return new LocalModuleBundle(input, _request, false);
    }
}
