using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    [GeneratedRegex(@"\Aflax_model(?:-\d{5}-of-\d{5})?\.msgpack\z", RegexOptions.CultureInvariant)]
    private static partial Regex FlaxName();

    [GeneratedRegex(@"\Atf_model(?:-\d{5}-of-\d{5})?\.h5\z", RegexOptions.CultureInvariant)]
    private static partial Regex TensorFlowName();

    private sealed record CheckpointFormat(string Stem, string Extension, Regex Names)
    {
        internal string File => Stem + Extension;

        internal string Shard(int i, int count) =>
            FormattableString.Invariant($"{Stem}-{i:00000}-of-{count:00000}{Extension}");

        internal bool HasSource(PublicRepository manifest) =>
            manifest.Files.Any(f => Names.IsMatch(f.Remote) || f.Remote == File + ".index.json");

        internal bool Matches(PipelineFile file) => Names.IsMatch(file.Name) &&
            file.Remote.EndsWith(Extension, StringComparison.Ordinal);
    }

    private static readonly CheckpointFormat Flax = new("flax_model", ".msgpack", FlaxName());
    private static readonly CheckpointFormat Keras = new("tf_model", ".h5", TensorFlowName());

    internal static bool IsConverted(string name) =>
        name.EndsWith(".msgpack", StringComparison.Ordinal) || name.EndsWith(".h5", StringComparison.Ordinal);

    private async Task<PipelineFile[]> SelectConvertedAsync(string repository, PublicRepository manifest, HubReadPolicy policy,
        CheckpointFormat format, CancellationToken ct)
    {
        var location = HubLocation.Parse(repository);
        var available = manifest.Files.Where(f => IsRepositoryPath(f.Remote) && f.Remote.EndsWith(format.Extension, StringComparison.Ordinal))
            .ToDictionary(f => f.Remote, StringComparer.Ordinal);
        var sources = new SortedDictionary<string, HashSet<string>?>(StringComparer.Ordinal);
        if (available.ContainsKey(format.File)) sources.Add(format.File, null);
        else if (manifest.Files.SingleOrDefault(f => f.Remote == format.File + ".index.json") is { } index)
        {
            if (index.Bytes <= 0 || index.Bytes > policy.MaxMetadataBytes) throw TensorSource.Invalid();
            var url = location.Resolve(manifest.Revision, index.Remote);
            using var json = JsonDocument.Parse(await ReadFileAsync(url, policy.MaxMetadataBytes, ct));
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("weight_map", out var map) ||
                map.ValueKind != JsonValueKind.Object) throw TensorSource.Invalid();
            var assigned = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in map.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.String || item.Value.GetString() is not { } name ||
                    !available.ContainsKey(name)) throw TensorSource.Invalid();
                if (!sources.TryGetValue(name, out var keys))
                {
                    if (sources.Count >= policy.MaxFiles) throw TensorSource.Invalid();
                    sources.Add(name, keys = new(StringComparer.Ordinal));
                }
                string key = format == Flax ? item.Name.Replace('/', '.') : item.Name;
                if (!assigned.Add(key) || !keys!.Add(key)) throw TensorSource.Invalid();
            }
        }
        else
        {
            foreach (string name in available.Keys.Where(name => format.Names.IsMatch(name)))
                sources.Add(name, null);
            int i = 0;
            foreach (string name in sources.Keys)
                if (name != format.Shard(++i, sources.Count)) throw TensorSource.Invalid();
            if (sources.Count == 0 && format == Keras &&
                available.Keys.Where(key => !key.Contains('/')).ToArray() is [var single])
                sources.Add(single, null);
        }
        if (sources.Count < 1 || sources.Count > policy.MaxFiles) throw TensorSource.Invalid();
        var result = new PipelineFile[sources.Count];
        int position = 0;
        int remaining = CheckpointHeaders.Remaining(policy.CheckpointHeaders, sources.Keys);
        long metadata = 0;
        foreach (var (remote, names) in sources)
        {
            var file = available[remote] with
            {
                Name = result.Length == 1 ? format.File : format.Shard(position + 1, result.Length)
            };
            Uri address = location.Resolve(manifest.Revision, remote);
            int count;
            if (policy.CheckpointHeaders?.TryGetValue(remote, out var cached) == true)
            {
                file = file with { CheckpointHeader = cached };
                (_, count) = await ReadConvertedAsync(address, file, policy, ct, expected: names);
            }
            else
            {
                // Capture only the consumed metadata. Prefetched payload bytes stay on the inspecting server.
                using var tape = new MemoryStream();
                using (var stream = new BrotliStream(tape, CompressionLevel.Fastest, true))
                using (var buffered = new BufferedStream(stream, 16 << 10))
                    (_, count) = await ReadConvertedAsync(address, file, policy, ct, buffered, names);
                file = file with { CheckpointHeader = CheckpointHeaders.Seal(tape, address, file, remaining) };
                remaining -= file.CheckpointHeader?.Length ?? 0;
            }
            metadata = checked(metadata + count);
            if (metadata > policy.MaxMetadataBytes) throw TensorSource.Invalid();
            result[position++] = file;
        }
        return result;
    }


    private async ValueTask WriteConvertedAsync(FileStream model, PipelineBundle bundle, PipelineFile file, FilePart[] parts,
        int headerBytes, CancellationToken ct)
    {
        long end = checked(parts[^1].Start + parts[^1].Length - 1);
        using var range = new RangeReader(this, Address(bundle, file), parts[0].Start, end, file.Bytes, ct);
        foreach (var part in parts)
        {
            var tensor = part.SourceLayout ?? throw TensorSource.Invalid();
            TensorSource.Validate(tensor, file.Bytes);
            long start = checked(headerBytes + part.Local);
            await new TensorTransfer(range, tensor).CopyAsync((offset, data, token) =>
                RandomAccess.WriteAsync(model.SafeFileHandle, data, checked(start + offset), token), model, start, ct);
        }
        if (range.Position != end + 1) throw TensorSource.Invalid();
    }

    private async Task<(WeightSlice[] Weights, int Bytes)> ReadConvertedAsync(Uri address, PipelineFile file,
        HubReadPolicy policy, CancellationToken ct, Stream? recording = null, ISet<string>? expected = null,
        Stream? local = null)
    {
        int limit = Math.Min(policy.MaxHeaderBytes, policy.MaxMetadataBytes);
        if (file.Bytes < 10 || limit < 1) throw TensorSource.Invalid();
        using var tape = CheckpointHeaders.Open(address, file, limit);
        async ValueTask Read(long offset, Memory<byte> data, CancellationToken cancellation)
        {
            if (local != null) await ReadLocalAsync(local, offset, data, cancellation);
            else if (tape == null) await ReadRangeAsync(address, offset, data, file.Bytes, cancellation);
            else await tape.ReadExactlyAsync(data, cancellation);
        }
        int readAhead = recording == null || policy.CheckpointHeaders != null
            ? 0 : (int)Math.Min(Math.Min(CheckpointRanges.WindowBytes, limit), file.Bytes / 8);
        (WeightSlice[] Weights, int Bytes) result;
        if (Keras.Matches(file))
        {
            var ranges = new CheckpointRanges(file.Bytes, limit, Read, readAhead, recording, ct, randomAccess: true);
            var directory = new Hdf5Directory(file.Name, file.Bytes, policy.MaxMetadataBytes, ranges);
            result = (await directory.ReadAsync(expected), ranges.MetadataBytes);
        }
        else
        {
            var parser = new FlaxMessagePack(file.Bytes, limit, Read, readAhead, recording, ct);
            var directory = new FlaxDirectory(file.Name, file.Bytes, policy.MaxMetadataBytes);
            result = (await directory.ReadAsync(parser, expected), parser.MetadataBytes);
        }
        if (tape != null && tape.ReadByte() != -1) throw TensorSource.Invalid();
        return result;
    }
}
