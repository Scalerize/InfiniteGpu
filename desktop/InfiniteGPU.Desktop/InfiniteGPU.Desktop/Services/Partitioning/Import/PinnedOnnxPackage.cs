using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Large exports stay on the public immutable Hub revision. The compiler deals in offsets,
/// while only the assigned stage worker materializes model data, before the existing ORT sandbox.</summary>
internal static class PinnedOnnxPackage
{
    internal sealed record Index(byte[] Graph, IReadOnlyDictionary<string, long> Files);
    private sealed record Weight(TensorProto Tensor, OnnxExternalTensor Range);

    internal static async Task<OnnxPackageDto?> InspectAsync(HubClient hub, HubGraph graph, Stream source,
        long inlineLimit, long maximum, CancellationToken ct)
    {
        if (graph.Captured && (maximum <= graph.Bytes || graph.Bytes > OnnxEnvelope.MaxCompilationHeaderBytes))
            throw new InvalidDataException("This capture requires external model storage.");
        if (!graph.Captured && (maximum <= inlineLimit || graph.Bytes > OnnxEnvelope.MaxCompilationHeaderBytes)) return null;
        if (source.Length != graph.Bytes) throw new InvalidDataException("Incomplete ONNX file.");
        var descriptors = new List<OnnxExternalTensor>();
        await Task.Run(() => new OnnxSignatureReader(source, ct).ReadPackage(
            inlineLimit, OnnxEnvelope.MaxCompilationHeaderBytes, descriptors), ct).ConfigureAwait(false);
        if (graph.Captured && descriptors.Count == 0)
            throw new InvalidDataException("The graph does not reference its checkpoint.");
        if (descriptors.Count == 0) return null;
        var locations = descriptors.Select(t => t.Location).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (!graph.Captured && graph.Bytes + descriptors.Sum(t => t.Bytes) <= inlineLimit &&
            !graph.WeightFilesExceed(locations, inlineLimit)) return null;
        if (descriptors.Any(t => t.Location == null))
            throw new NotSupportedException("Large ONNX exports must identify their external files.");
        var pinned = await hub.OpenGraphRangesAsync(graph, locations, maximum - graph.Bytes, true, ct)
            .ConfigureAwait(false);
        foreach (var descriptor in descriptors) descriptor.OffsetIn(pinned.Assets[descriptor.Location!]);
        return new(graph.Repository, graph.Revision, graph.File, graph.Bytes, graph.Digest,
            pinned.Assets.Values.Sum(file => file.Reservation)) { Captured = graph.Captured, WeightOrigins = graph.WeightOrigins };
    }

    internal static Task<Index> PrepareAsync(HubClient hub, OnnxPackageDto package, byte[] graph,
        CancellationToken ct) => PrepareAsync(hub, package, graph, OnnxEnvelope.MaxCompilationHeaderBytes, ct);

    internal static async Task<Index> PrepareAsync(HubClient hub, OnnxPackageDto package, byte[] graph,
        int headerLimit, CancellationToken ct)
    {
        headerLimit = Math.Min(headerLimit, OnnxEnvelope.MaxCompilationHeaderBytes);
        if (graph.Length != package.GraphBytes || graph.Length > headerLimit)
            throw new InvalidDataException("Invalid graph size.");
        if (package.Captured && (!HubGraph.IsCapture(package.File, package.Digest) ||
            Convert.ToHexStringLower(SHA256.HashData(graph)) != package.Digest))
            throw new InvalidDataException("Captured graph digest mismatch.");
        var model = new OnnxEnvelope(true, true, ct).Read(graph);
        var weights = model.Graph.Initializer
            .Where(w => w.DataLocation == TensorProto.Types.DataLocation.External || w.ExternalData.Count > 0)
            .Select(w => new Weight(w, OnnxExternalTensor.Read(w, true))).ToArray();
        var files = await OpenAsync(hub, package, weights.Select(w => w.Range.Location!), true, ct).ConfigureAwait(false);
        if (weights.Length == 0 || files.Assets.Values.Sum(f => f.Reservation) != package.WeightBytes)
            throw new InvalidDataException("External weight manifest mismatch.");
        var metadata = new List<(TensorProto Tensor, string Location, long Start)>();
        // The serialized protobuf length depends only on the lengths of raw_data.
        // Share one size placeholder until the entire rewritten header is admitted.
        var placeholder = new byte[TensorLayout.MaxMetadataVectorBytes];
        var centers = model.Graph.Node.Where(n => n.Domain is "" or "ai.onnx" &&
                n.OpType == "QLinearConv" && n.Input.Count >= 6)
            .Select(n => n.Input[5]).ToHashSet(StringComparer.Ordinal);
        long inlineBytes = 0;
        foreach (var (tensor, range) in weights)
        {
            ct.ThrowIfCancellationRequested();
            long start = range.OffsetIn(files.Assets[range.Location!]);
            tensor.ExternalData.Clear();
            // Read shared, single-byte zero points once, alongside the bounded
            // shape vectors. Convolution centers also require an equality
            // check across channels before the planner can split them.
            if (range.Dimensions.Length <= 1 && range.Bytes <= placeholder.Length &&
                (range.Type is 1 or 6 or 7 or 11 ||
                 range.Type is 2 or 3 && (range.Bytes == 1 || centers.Contains(tensor.Name))))
            {
                if (range.Bytes > headerLimit - inlineBytes ||
                    range.Bytes > 0 && metadata.Count == HubClient.GraphRanges.MaxRuns) throw OnnxEnvelope.Limits();
                inlineBytes += range.Bytes;
                tensor.DataLocation = TensorProto.Types.DataLocation.Default;
                tensor.RawData = UnsafeByteOperations.UnsafeWrap(placeholder.AsMemory(0, (int)range.Bytes));
                if (range.Bytes > 0) metadata.Add((tensor, range.Location!, start));
            }
            else
            {
                tensor.ExternalData.Add(new StringStringEntryProto { Key = "location", Value = range.Location! });
                tensor.ExternalData.Add(new StringStringEntryProto { Key = "offset", Value = start.ToString(CultureInfo.InvariantCulture) });
                tensor.ExternalData.Add(new StringStringEntryProto { Key = "length", Value = range.Bytes.ToString(CultureInfo.InvariantCulture) });
            }
        }
        WeightDimensions.Fold(model, ct);
        if (model.CalculateSize() > headerLimit) throw OnnxEnvelope.Limits();
        var shapeData = new GraphRange[metadata.Count];
        for (int i = 0; i < metadata.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (tensor, location, start) = metadata[i];
            var bytes = new byte[tensor.RawData.Length];
            tensor.RawData = UnsafeByteOperations.UnsafeWrap(bytes);
            shapeData[i] = new(location, start, bytes.Length, bytes.Length, bytes);
        }
        await files.ReadAsync(shapeData, package.WeightBytes, ct).ConfigureAwait(false);
        return new(model.ToByteArray(), files.Assets.ToDictionary(pair => pair.Key, pair => pair.Value.Reservation,
            StringComparer.Ordinal));
    }

    internal static async Task<byte[]> ExpandAsync(HubClient hub, OnnxCompilationDto spec, byte[] stage,
        CancellationToken ct, Action<long>? transferred = null)
    {
        if (spec.Package == null || spec.MaxStageModelBytes <= 0 || spec.MaxStageModelBytes > Array.MaxLength ||
            spec.MaxStageModelBytes > spec.MaxTransferBytes || stage.Length > OnnxEnvelope.MaxCompilationHeaderBytes)
            throw new InvalidDataException("Invalid pinned stage size.");
        var (model, parts) = Reserve(stage, (int)spec.MaxStageModelBytes, ct);
        if (parts.Count == 0) return model;
        var files = await OpenAsync(hub, spec.Package, parts.Select(p => p.Location), false, ct).ConfigureAwait(false);
        long bytes = await files.ReadAsync(parts, spec.MaxStageModelBytes, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        transferred?.Invoke(bytes);
        return model;
    }

    // Reserve raw_data directly in the final protobuf. No tensor-sized scratch array
    // and no second serialization of the complete stage after the network transfer.
    internal static (byte[] Model, List<GraphRange> Parts) Reserve(byte[] stage, int length, CancellationToken ct)
    {
        _ = new OnnxEnvelope(true, true, ct).Read(stage);
        using var source = new MemoryStream(stage, writable: false);
        var plan = new OnnxSignatureReader(source, ct).ReadPackage(Math.Max(stage.Length, length),
            OnnxEnvelope.MaxCompilationHeaderBytes, stageBands: true);
        if (plan.FinalBytes != length) throw new InvalidDataException("The graph differs from its stage reservation.");
        if (plan.Edits.Count == 0) return (stage, []);
        var model = GC.AllocateUninitializedArray<byte>(length);
        var parts = new List<GraphRange>(plan.Edits.Count);
        int read = 0, written = 0;
        foreach (var edit in plan.Edits)
        {
            ct.ThrowIfCancellationRequested();
            int count = checked((int)edit.Start - read);
            stage.AsSpan(read, count).CopyTo(model.AsSpan(written));
            read = checked((int)edit.End);
            written += count;
            edit.Replacement.CopyTo(model.AsSpan(written));
            written += edit.Replacement.Length;
            if (edit.Tensor is not { } range) continue;
            if (range.Location == null || range.Bytes <= 0 || range.Bytes > length - written || range.Offset == null ||
                range.Length == null || range.Run.HasValue != range.Stride.HasValue ||
                range.Run is <= 0 or > int.MaxValue)
                throw new InvalidDataException("Invalid stage weight size.");
            parts.Add(new(range.Location, range.Offset.Value, range.Stride ?? range.Bytes,
                (int)(range.Run ?? range.Bytes), model.AsMemory(written, (int)range.Bytes)));
            written += (int)range.Bytes;
        }
        if (stage.Length - read != model.Length - written) throw new InvalidDataException("Wrong stage length.");
        stage.AsSpan(read).CopyTo(model.AsSpan(written));
        return (model, parts);
    }

    private static Task<HubClient.GraphRanges> OpenAsync(HubClient hub, OnnxPackageDto package,
        IEnumerable<string> locations, bool inspect, CancellationToken ct)
    {
        var graph = new HubGraph(package.Repository, package.Revision, "", package.File, package.GraphBytes, package.Digest)
            { Captured = package.Captured, WeightOrigins = package.WeightOrigins };
        return hub.OpenGraphRangesAsync(graph, locations.Distinct(StringComparer.Ordinal),
            package.WeightBytes, inspect, ct);
    }
}
