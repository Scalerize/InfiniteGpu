using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Same canonical source identity as engine/weights.py. Only local aliases enter the digest.</summary>
public static class SnapshotIdentity
{
    private readonly record struct Entry(string Alias, long Bytes, string Digest);

    public static string Fingerprint(this CheckpointSnapshot snapshot) =>
        Hash(snapshot.MetadataFiles ?? new Dictionary<string, byte[]> { ["config.json"] = snapshot.Configuration },
            snapshot.Shards, snapshot.Adapters);

    public static string Complete(IReadOnlyDictionary<string, byte[]> files) => Hash(files, [], []);

    private static string Hash(IReadOnlyDictionary<string, byte[]> metadata, IReadOnlyList<SnapshotShard> shards,
        IReadOnlyList<SnapshotAdapter> adapters)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartArray();
        foreach (var item in metadata.Select(p => new Entry(p.Key, p.Value.Length,
                     Convert.ToHexStringLower(SHA256.HashData(p.Value))))
                 .Concat(shards.Select(Describe)).OrderBy(i => i.Alias, StringComparer.Ordinal))
        {
            writer.WriteStartArray();
            writer.WriteStringValue(item.Alias);
            writer.WriteNumberValue(item.Bytes);
            writer.WriteStringValue(item.Digest);
            writer.WriteEndArray();
        }
        foreach (var adapter in adapters)
        {
            string digest = Hash(new Dictionary<string, byte[]> { ["adapter_config.json"] = adapter.Configuration },
                [adapter.Shard], []);
            writer.WriteStartArray();
            writer.WriteStringValue("adapter");
            writer.WriteStringValue(adapter.Revision);
            // Python always encodes a scale as a float, including integral values.
            var number = adapter.Scale.ToString("R", CultureInfo.InvariantCulture).Replace('E', 'e');
            if (!number.Contains('.') && !number.Contains('e')) number += ".0";
            writer.WriteRawValue(number);
            writer.WriteStringValue(digest);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
        writer.Flush();
        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    private static Entry Describe(SnapshotShard shard)
    {
        Span<byte> size = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(size, shard.Header.Length);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(size);
        hash.AppendData(shard.Header);
        return new(shard.Alias, shard.Bytes, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }
}
