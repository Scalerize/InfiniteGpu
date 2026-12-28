using System.Buffers;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private sealed record SelectedWeight(WeightSlice Logical, WeightSlice Physical, bool Transpose);

    /// <summary>Assemble only the selected parameters as a bounded FP32 SafeTensors file.
    /// No offset, length, shape or dtype is accepted from the process choosing the names.</summary>
    public async Task<byte[]> ReadTrainableAsync(CheckpointSnapshot snapshot, TrainingSelection selection,
        long maximum, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        selection.Validate(snapshot.Fingerprint());
        if (!BitConverter.IsLittleEndian || maximum <= 0 || !HubRevision.ValidName(snapshot.Location.Repository) ||
            !HubRevision.ValidCommit(snapshot.Revision) || snapshot.Library is not ("transformers" or "diffusers" or "module") ||
            snapshot.IsPipeline || snapshot.Library != "transformers" && snapshot.Adapters.Count != 0)
            throw InvalidSelection();
        long limit = Math.Min(128L << 20, maximum);
        var selected = snapshot.Adapters.Count == 0 ? snapshot.Shards : snapshot.Adapters.Select(a => a.Shard).ToArray();
        var sources = selected.ToDictionary(s => s.Alias, StringComparer.Ordinal);
        var addresses = new Dictionary<string, (Uri, PipelineFile)>(StringComparer.Ordinal);
        var assets = new Dictionary<string, GraphAsset>(StringComparer.Ordinal);
        var seen = new HashSet<(string, long)>();
        var weights = new List<SelectedWeight>(selection.Parameters.Length);
        long total = 0;
        foreach (var parameter in selection.Parameters)
        {
            ct.ThrowIfCancellationRequested();
            string alias = parameter.File;
            if (!sources.TryGetValue(alias, out var file)) throw InvalidSelection();
            if (!assets.TryGetValue(alias, out var asset))
            {
                asset = TrainingAsset(file);
                assets.Add(alias, asset);
                addresses.Add(alias, (TrainingAddress(snapshot, file),
                    new PipelineFile(file.Remote, alias, file.SourceBytes, null)));
            }

            var dense = file.Storage?.Logical ?? asset.Tensors!;
            if (!dense.TryGetValue(parameter.Name, out var logical) || logical.DType is not ("F32" or "F16" or "BF16") ||
                logical.Dimensions.Length > 32 || logical.Dimensions.Any(n => n < 1)) throw InvalidSelection();
            var view = file.Storage?.Resolve(parameter.Name);
            var physical = view?.Tensor ?? logical;
            long bytes = TensorSource.ByteLength("F32", logical.Dimensions);
            if (bytes <= 0 || bytes > limit - total || logical.Length != physical.Length ||
                !seen.Add((alias, physical.Offset))) throw InvalidSelection();
            weights.Add(new(logical with { Name = parameter.Parameter, File = alias, DType = "F32", Length = bytes },
                physical, view?.Permutation != null));
            total += bytes;
        }

        byte[] directory = CompactHeader(weights.Select(w => w.Logical).ToArray());
        if (directory.Length > limit - total) throw InvalidSelection();
        byte[] buffer = GC.AllocateUninitializedArray<byte>((int)total + directory.Length);
        directory.CopyTo(buffer, 0);
        int start = directory.Length;
        var ranges = new GraphRange[weights.Count];
        for (int i = 0; i < ranges.Length; i++)
        {
            var weight = weights[i];
            int length = checked((int)weight.Physical.Length);
            ranges[i] = new(weight.Logical.File, weight.Physical.Offset, length, length, buffer.AsMemory(start, length));
            start += (int)weight.Logical.Length;
        }
        var reader = new GraphRanges(this, addresses, assets);
        await reader.ReadAsync(ranges, limit, ct).ConfigureAwait(false);
        start = directory.Length;
        foreach (var weight in weights)
        {
            ct.ThrowIfCancellationRequested();
            int size = (int)weight.Logical.Length;
            ToSingle(weight, buffer.AsMemory(start, size), ct);
            start += size;
        }
        return buffer;
    }

    private static GraphAsset TrainingAsset(SnapshotShard file)
    {
        if (file.Storage is { } storage) return storage.AsGraphAsset();
        if (!file.Remote.EndsWith(".safetensors", StringComparison.Ordinal)) throw InvalidSelection();
        var dense = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
        SafeTensorArchive.ParseHeader(dense, file.Alias, file.Header, file.SourceBytes);
        return new(file.SourceBytes, dense);
    }

    private static Uri TrainingAddress(CheckpointSnapshot snapshot, SnapshotShard file)
    {
        if (snapshot.Adapters.Count == 0)
        {
            if (!CaptureWeight(file.Remote)) throw InvalidSelection();
            return snapshot.Location.Resolve(snapshot.Revision, file.Remote);
        }
        var origin = snapshot.Adapters.Single(a => a.Shard == file);
        if (!HubRevision.ValidName(origin.Repository) || !origin.SourceFile.EndsWith(".safetensors", StringComparison.Ordinal))
            throw InvalidSelection();
        return HubLocation.Parse(origin.Repository).Resolve(origin.Revision, origin.SourceFile);
    }

    private static void ToSingle(SelectedWeight weight, Memory<byte> data, CancellationToken ct)
    {
        // Expand in reverse so a half precision value cannot overwrite an unread value.
        var floats = MemoryMarshal.Cast<byte, float>(data.Span);
        var words = MemoryMarshal.Cast<byte, ushort>(data.Span);
        for (int i = floats.Length - 1; i >= 0; i--)
        {
            if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
            float value = weight.Physical.DType switch
            {
                "F32" => floats[i],
                "F16" => (float)BitConverter.UInt16BitsToHalf(words[i]),
                "BF16" => BitConverter.Int32BitsToSingle(words[i] << 16),
                _ => throw InvalidSelection()
            };
            if (!float.IsFinite(value)) throw InvalidSelection();
            floats[i] = value;
        }
        if (!weight.Transpose) return;
        byte[] scratch = ArrayPool<byte>.Shared.Rent(data.Length);
        try
        {
            int channels = checked((int)weight.Logical.Dimensions[0]);
            int inputs = checked((int)weight.Logical.Dimensions[1]);
            data.CopyTo(scratch);
            TensorTransfer.Permute(scratch.AsMemory(0, data.Length), data, sizeof(float), channels, inputs,
                floats.Length / channels / inputs);
        }
        finally { ArrayPool<byte>.Shared.Return(scratch, clearArray: true); }
    }

    private static InvalidDataException InvalidSelection() =>
        new("The selected trainable parameters are missing, ambiguous or exceed the local training limits.");
}
