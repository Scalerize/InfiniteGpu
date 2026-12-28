using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Storage;

public sealed partial class TensorCache
{
    private sealed record ArchivePart(long Bytes, long PrivateBytes, long FutureBytes, bool Replace, bool Fragment = false);

    /// <summary>Validate the complete pinned layout once before accepting phase ordinals.
    /// The permanent file and exactly one replaceable archive belong to this sandbox.</summary>
    public async Task<HubPhases> OpenPhasesAsync(HubClient client, HubManifest manifest, long memoryBytes,
        string directory, CancellationToken ct, long reserveBytes = 0, int connections = DefaultConnections,
        long? archiveCapacity = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfNegative(reserveBytes);
        ct.ThrowIfCancellationRequested();
        manifest.Revision.Validate();
        manifest.Stage.Validate(memoryBytes);
        long capacity = archiveCapacity ?? _limit;
        if (capacity <= 0 || capacity > _limit) throw new IOException("Invalid private weight budget.");
        var plan = new WeightPhasePlan(manifest.Stage, capacity);
        long total = ValidateLayout(manifest);
        var groups = manifest.Weights.GroupBy(w => plan.Part(w.Slice.Name))
            .ToDictionary(g => g.Key, g => g.ToArray());
        var core = manifest with { Weights = groups[WeightPhasePlan.Fixed] };
        long payload = core.Weights.Sum(w => w.Slice.Length);
        if (payload != plan.FixedBytes) throw new InvalidDataException("Unexpected fixed parameter size.");
        var phases = new (HubManifest Manifest, ArchivePart Part)[plan.Groups.Length];
        long additional = 0;
        long accounted = payload;
        for (int i = 0; i < phases.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var weights = groups[i];
            long bytes = weights.Sum(w => w.Slice.Length);
            if (bytes <= 0 || bytes > plan.LargestBytes) throw new InvalidDataException("Unexpected weight phase size.");
            var header = HubClient.CompactHeader(Array.ConvertAll(weights, static w => w.Slice));
            if (header.Length > memoryBytes) throw new InvalidDataException("Weight phase header exceeds memory budget.");
            additional = Math.Max(additional, checked(bytes + header.Length));
            accounted = checked(accounted + bytes);
            phases[i] = (manifest with { Weights = weights },
                new(bytes, checked(payload + bytes), plan.LargestBytes - bytes, true));
        }
        foreach (var rows in plan.Intervals)
        {
            ct.ThrowIfCancellationRequested();
            var weights = groups[rows.First];
            long size = checked(rows.Stride * rows.SourceRows);
            if (!manifest.Revision.HasNativeRows || weights.Length != rows.Members.Length ||
                weights.Any(w => w.Slice.SourceLayout != null || w.Slice.Dimensions[0] != rows.SourceRows ||
                    w.Slice.Length % rows.SourceRows != 0) || size != weights.Sum(w => w.Slice.Length))
                throw new InvalidDataException("This projection has no contiguous row layout.");
            var slices = Slice(weights, rows, rows.First);
            int header = HubClient.CompactHeader(Array.ConvertAll(slices, static w => w.Slice)).Length;
            if (header > memoryBytes) throw new InvalidDataException("Weight row header exceeds memory budget.");
            additional = Math.Max(additional, checked(rows.Height * rows.Stride + header));
            accounted = checked(accounted + size);
        }
        if (accounted != total) throw new InvalidDataException("Incomplete weight phase assignment.");

        string target = Path.GetFullPath(directory);
        var initial = await FetchCoreAsync(client, core, memoryBytes, ct, connections, null, false, true,
            target, checked(reserveBytes + additional), new(payload, payload, plan.LargestBytes, false));
        return new(capacity, plan.Count, initial, (index, token) =>
        {
            if (index >= phases.Length)
            {
                var rows = plan.Find(index);
                var fragment = manifest with { Weights = Slice(groups[rows.First], rows, index) };
                long length = checked(rows.HeightAt(index) * rows.Stride);
                long privateBytes = checked(payload + length);
                // A row interval is never a cache hit for a whole named matrix and
                // cannot be advertised or persisted as one, even for the short last part.
                return FetchCoreAsync(client, fragment, memoryBytes, token, connections, null, false, false,
                    target, 0, new(length, privateBytes, _limit - privateBytes, true, true));
            }
            var next = phases[index];
            // The first allocation left room for both future scratch and the largest
            // phase. The tokenizer and other private files can now occupy that room.
            return FetchCoreAsync(client, next.Manifest, memoryBytes, token, connections, null, false, true,
                target, 0, next.Part);
        });
    }

    private static HubWeight[] Slice(HubWeight[] weights, WeightPhasePlan.RowPlan rows, int phase)
    {
        int start = rows.StartRow(phase), height = rows.HeightAt(phase);
        var result = new HubWeight[weights.Length];
        for (int i = 0; i < weights.Length; ++i)
        {
            var tensor = weights[i].Slice;
            long stride = tensor.Length / rows.SourceRows;
            long from = checked(start * stride), bytes = checked(height * stride);
            if (from < 0 || bytes <= 0 || from > tensor.Length - bytes)
                throw new InvalidDataException("Projection rows exceed the assigned tensor.");
            var slice = tensor with { Offset = checked(tensor.Offset + from), Length = bytes,
                Dimensions = WeightPhasePlan.RowPlan.Dimensions(tensor.Dimensions, height), PreviousPayloadEnd = -1 };
            result[i] = weights[i] with { Slice = slice };
        }
        return result;
    }

    private static void ReleasePreviousPhase(string directory)
    {
        string path = Path.Combine(directory, WeightPhasePlan.FileName);
        var file = new FileInfo(path);
        if (!file.Exists) return;
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || !TryEvict(file))
            throw new IOException("The previous weight phase is not available for replacement.");
    }
}
