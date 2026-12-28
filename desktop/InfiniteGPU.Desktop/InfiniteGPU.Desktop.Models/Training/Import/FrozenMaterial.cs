using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.Desktop.Services;

/// <summary>One isolated metadata pass selects names. A fresh process sees exactly those parameters.</summary>
internal sealed record FrozenMaterial(CheckpointSnapshot Snapshot, byte[] Request, long Maximum,
    LocalModuleBundle? Program = null, IReadOnlyList<string>? Parameters = null)
{
    [SupportedOSPlatform("windows")]
    internal async Task<(CapturedProgram Program, OnnxPackageDto Weights)> CaptureAsync(
        HubClient hub, long limit, CancellationToken ct)
    {
        void Write(string folder)
        {
            if (Program == null) LibrarySource.Write(folder, Snapshot, Request, ct);
            else
            {
                Program.Stage(folder, ct);
                SnapshotShard.WriteHeaders(folder, Snapshot.Shards, ct);
            }
        }
        LocalModuleApproval? approval = Program == null ? null : new(Convert.FromHexString(Program.SourceSha256));
        var choice = await CaptureWorker.SelectTrainingAsync(Write, ct, approval).ConfigureAwait(false);
        var selection = JsonSerializer.Deserialize<TrainingSelection>(choice, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("A supervised task must select the parameters to train.");
        selection.Validate(Snapshot.Fingerprint());
        if (Parameters != null && !selection.Parameters.Select(p => p.Parameter)
                .ToHashSet(StringComparer.Ordinal).SetEquals(Parameters))
            throw new InvalidDataException("The selected parameters differ from the requested names.");
        var state = await hub.ReadTrainableAsync(Snapshot, selection, limit, ct).ConfigureAwait(false);
        var raw = await CaptureWorker.RunAsync(folder =>
        {
            Write(folder);
            File.WriteAllBytes(Path.Combine(folder, "selection.json"), choice);
            File.WriteAllBytes(Path.Combine(folder, "trainable.safetensors"), state);
        }, limit, ct, approval: approval).ConfigureAwait(false);
        // Detach the private weight ports while the capture still uses verified shard aliases.
        // Only the portable derivative is subsequently bound to immutable Hub files.
        var compiled = OnnxTrainingCapture.Assemble(raw, limit, ct);
        var bound = FrozenDerivative.Bind(Snapshot, selection, state, compiled.Graph, compiled.Manifest, limit, ct);
        var graph = Snapshot.BindGraph(bound.Graph);
        using var buffer = new MemoryStream(bound.Graph, writable: false);
        var pinned = await PinnedOnnxPackage.InspectAsync(hub, graph, buffer, limit, Maximum, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Missing external weights on a staged training graph.");
        return (compiled with { Graph = bound.Graph, Manifest = bound.Manifest }, pinned);
    }
}
