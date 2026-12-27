using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed record OnnxEdit(long Start, long End, byte[] Replacement, OnnxExternalTensor? Tensor);
internal sealed record PreparedGraph(string Path, long Bytes);

/// <summary>Bind the immutable graph and its selected weights into a self-contained, uploadable ONNX stream.</summary>
internal sealed record OnnxPackage(long SourceBytes, long FinalBytes, IReadOnlyList<OnnxEdit> Edits)
{
    internal static async Task<PreparedGraph> PrepareAsync(HubClient hub, HubGraph graph, string sourcePath,
        string scratch, long maximum, CancellationToken ct, HubReadPolicy? policy = null)
    {
        policy ??= new();
        await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.RandomAccess);
        if (source.Length != graph.Bytes) throw new InvalidDataException("Incomplete graph download.");
        var plan = await Task.Run(() => new OnnxSignatureReader(source, ct).ReadPackage(maximum, policy.MaxMetadataBytes), ct)
            .ConfigureAwait(false);
        if (plan.Edits.Count == 0) return new(sourcePath, graph.Bytes);
        var tensors = plan.Edits.Select(edit => edit.Tensor).OfType<OnnxExternalTensor>().ToArray();
        var locations = tensors.Select(t => t.Location).OfType<string>().Distinct(StringComparer.Ordinal);
        var weights = await hub.DownloadGraphWeightsAsync(graph, locations, tensors.Any(t => t.Location == null),
            scratch, maximum, ct, policy).ConfigureAwait(false);
        string destination = System.IO.Path.Combine(scratch, "assembled.onnx");
        await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await plan.WriteAsync(source, target, weights, ct).ConfigureAwait(false);
        return new(destination, plan.FinalBytes);
    }

    internal async Task WriteAsync(Stream source, Stream output, IReadOnlyList<GraphWeightFile> assets, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (source.Length != SourceBytes || output.Position != 0 || output.Length != 0)
            throw new InvalidDataException("Invalid graph stream positions.");
        var named = assets.Where(f => f.Location.Length != 0).ToDictionary(f => f.Location, StringComparer.Ordinal);
        var files = assets.ToDictionary(f => f.LocalFile, StringComparer.Ordinal);
        var checkpoint = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
        if (Edits.Any(edit => edit.Tensor is { Location: null }))
            foreach (var asset in assets)
                if (asset.Tensors != null)
                    foreach (var (name, tensor) in asset.Tensors)
                        if (!checkpoint.TryAdd(name, tensor)) throw new InvalidDataException("Ambiguous SafeTensors weight name.");

        FileStream? last = null;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            source.Position = 0;
            foreach (var edit in Edits)
            {
                ct.ThrowIfCancellationRequested();
                if (edit.Start < source.Position || edit.End > SourceBytes || edit.Start >= edit.End)
                    throw new InvalidDataException("Invalid graph edit range.");
                await CopyAsync(source, edit.Start - source.Position).ConfigureAwait(false);
                await output.WriteAsync(edit.Replacement, ct).ConfigureAwait(false);
                source.Position = edit.End;
                if (edit.Tensor == null) continue;
                var slice = edit.Tensor.Resolve(named, checkpoint);
                if (last == null || !string.Equals(last.Name, slice.File, StringComparison.Ordinal))
                {
                    if (last != null) await last.DisposeAsync().ConfigureAwait(false);
                    last = new FileStream(slice.File, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
                        FileOptions.Asynchronous | FileOptions.RandomAccess);
                }
                await files[slice.File].CopyRangeAsync(last, output, slice.Start, slice.Length, buffer, ct)
                    .ConfigureAwait(false);
            }
            await CopyAsync(source, SourceBytes - source.Position).ConfigureAwait(false);
            if (output.Position != FinalBytes) throw new InvalidDataException("Unexpected assembled ONNX length.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (last != null) await last.DisposeAsync().ConfigureAwait(false);
        }

        async ValueTask CopyAsync(Stream input, long bytes)
        {
            while (bytes > 0)
            {
                var chunk = buffer.AsMemory(0, (int)Math.Min(buffer.Length, bytes));
                await input.ReadExactlyAsync(chunk, ct).ConfigureAwait(false);
                await output.WriteAsync(chunk, ct).ConfigureAwait(false);
                bytes -= chunk.Length;
            }
        }
    }
}
