using System.Buffers.Binary;

namespace InfiniteGPU.Compute.Models;

internal static partial class TorchCheckpoint
{
    internal readonly record struct Access(int Readers, Stream? Recording, int InspectionBytes);
    private readonly record struct Counter(long Offset, long Value);
    private readonly record struct CounterGroup(int First, int After);

    private static async Task<Index> LegacyAsync(string file, byte[] signature, long length, int maxHeaderBytes,
        Func<long, Memory<byte>, CancellationToken, Task> read, Access access, CancellationToken ct)
    {
        // Only catalog inspection may read ahead, split between the stream and the storage
        // directory. The exact prefix and verified counts alone are cached for workers.
        int window = (int)Math.Min(Math.Min(length / 16, maxHeaderBytes), access.InspectionBytes / 2);
        var prefix = new CheckpointRanges(length, maxHeaderBytes, (offset, buffer, token) =>
            new ValueTask(read(offset, buffer, token)), window, access.Recording, ct);
        var index = await TorchStateDictionary.ReadLegacyAsync(signature, length, maxHeaderBytes, ReadPrefixAsync, ct)
            .ConfigureAwait(false);
        var records = new Dictionary<string, Record>(index.Storages.Length, StringComparer.Ordinal);
        var counters = new Counter[index.Storages.Length];
        long position = index.DataStart;
        for (int i = 0; i < counters.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var storage = index.Storages[i];
            counters[i] = new(position, storage.Count);
            long size = checked(storage.Count * storage.Width);
            records.Add("data/" + storage.Key, new(checked(position + sizeof(long)), size)
            {
                PreviousPayloadEnd = i == 0 ? -1 : position
            });
            position = checked(position + sizeof(long) + size);
        }
        if (position != length) throw Invalid();

        var groups = GroupCounters(counters, window);
        if (access.Readers <= 1)
        {
            foreach (var group in groups) await CheckCountsAsync(group, ct).ConfigureAwait(false);
        }
        else
        {
            await Parallel.ForEachAsync(groups, new ParallelOptions
            {
                CancellationToken = ct, MaxDegreeOfParallelism = access.Readers
            }, CheckCountsAsync).ConfigureAwait(false);
        }

        // Parallel reads may finish out of order. Replay verifies the same counts in file order.
        if (access.Recording is { } recording)
        {
            Span<byte> count = stackalloc byte[sizeof(long)];
            foreach (var counter in counters)
            {
                BinaryPrimitives.WriteInt64LittleEndian(count, counter.Value);
                recording.Write(count);
            }
        }
        return Build(file, index.Dictionary, records, index.DataStart + sizeof(long) * (long)counters.Length);

        async Task ReadPrefixAsync(long offset, Memory<byte> data, CancellationToken token)
        {
            while (!data.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                int cached = prefix.Available(offset, data.Length).Length;
                var chunk = await prefix.ReadAsync(offset, cached > 0 ? cached : data.Length).ConfigureAwait(false);
                chunk.CopyTo(data);
                data = data[chunk.Length..];
                offset += chunk.Length;
            }
        }

        async ValueTask CheckCountsAsync(CounterGroup group, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            long offset = counters[group.First].Offset;
            int count = checked((int)(counters[group.After - 1].Offset - offset + sizeof(long)));
            var cached = prefix.Available(offset, count);
            if (cached.Length != count)
            {
                var bytes = GC.AllocateUninitializedArray<byte>(count);
                cached.CopyTo(bytes);
                await read(offset + cached.Length, bytes.AsMemory(cached.Length), token).ConfigureAwait(false);
                cached = bytes;
            }
            for (int i = group.First; i < group.After; i++)
                if (I64(cached.Span, (int)(counters[i].Offset - offset)) != counters[i].Value) throw Invalid();
        }
    }

    private static IEnumerable<CounterGroup> GroupCounters(Counter[] counters, int budget)
    {
        // Each bridged gap saves exactly one request and costs the intervening payload size.
        // Consume the shortest gaps first to minimize requests under the byte allowance.
        bool[]? joined = null;
        if (budget > 0)
        {
            joined = new bool[counters.Length];
            foreach (int i in Enumerable.Range(1, counters.Length - 1).Where(i => Gap(i) <= budget).OrderBy(Gap))
            {
                long cost = Gap(i);
                if (cost > budget) break;
                budget -= (int)cost;
                joined[i] = true;
            }
        }

        int start = 0;
        for (int i = 1; i < counters.Length; i++)
        {
            if (joined != null && joined[i]) continue;
            yield return new(start, i);
            start = i;
        }
        yield return new(start, counters.Length);
        long Gap(int i) => counters[i].Offset - counters[i - 1].Offset - sizeof(long);
    }
}
