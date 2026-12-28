using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Models;

/// <summary>Test-only writer for contiguous F32 storage and scalar configuration fields.
/// The archive uses the tensor-only torch.save layout consumed by the C# Hub reader.</summary>
internal static class SpatialTensorArchive
{
    internal sealed record Entry(WeightSlice Slice, byte[] Payload, long[]? Strides = null);

    internal static void Write(string file, IReadOnlyList<Entry> entries, JsonElement configuration = default)
    {
        using var output = File.Create(file);
        using var zip = new ZipArchive(output, ZipArchiveMode.Create);
        using (var stream = NewEntry("data.pkl"))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write((byte)0x80);
            writer.Write((byte)2);
            writer.Write("}("u8);
            bool embedded = configuration.ValueKind != JsonValueKind.Undefined;
            if (embedded)
            {
                Text(writer, "state_dict");
                writer.Write("}("u8);
            }
            for (int i = 0; i < entries.Count; i++) Descriptor(writer, entries[i], Key(i));
            if (embedded)
            {
                writer.Write("u"u8);
                Text(writer, "hyper_parameters");
                Settings(writer, configuration);
            }
            writer.Write("u."u8);
        }
        using (var order = NewEntry("byteorder")) order.Write("little"u8);
        for (int i = 0; i < entries.Count; ++i)
        {
            using var storage = NewEntry("data/" + Key(i));
            storage.Write(entries[i].Payload);
        }

        static string Key(int index) => index.ToString(CultureInfo.InvariantCulture);
        Stream NewEntry(string name) => zip.CreateEntry("archive/" + name, CompressionLevel.NoCompression).Open();
    }

    private static void Descriptor(BinaryWriter writer, Entry entry, string key)
    {
        var shape = entry.Slice.Dimensions;
        var strides = new long[shape.Length];
        long count = 1;
        for (int i = shape.Length - 1; i >= 0; --i)
        {
            strides[i] = count;
            count = checked(count * shape[i]);
        }
        if (entry.Slice.DType != "F32" || entry.Payload.Length != checked(count * sizeof(float)))
            throw new InvalidDataException("Expected contiguous F32 fixture weights.");
        Text(writer, entry.Slice.Name);
        writer.Write("ctorch._utils\n_rebuild_tensor\n(("u8);
        Text(writer, "storage");
        writer.Write("ctorch\nFloatStorage\n"u8);
        Text(writer, key);
        Text(writer, "cpu");
        Integer(writer, count);
        writer.Write("tQ"u8);
        Integer(writer, 0);
        Tuple(shape);
        Tuple(entry.Strides ?? strides);
        writer.Write("tR"u8);

        void Tuple(long[] values)
        {
            writer.Write("("u8);
            foreach (long value in values) Integer(writer, value);
            writer.Write("t"u8);
        }
    }

    private static void Settings(BinaryWriter writer, JsonElement field)
    {
        switch (field.ValueKind)
        {
            case JsonValueKind.Object:
                writer.Write("}("u8);
                foreach (var item in field.EnumerateObject())
                {
                    Text(writer, item.Name);
                    Settings(writer, item.Value);
                }
                writer.Write("u"u8);
                break;
            case JsonValueKind.Number when field.TryGetInt32(out int n):
                Integer(writer, n);
                break;
            case JsonValueKind.Number:
                Span<byte> bytes = stackalloc byte[8];
                BinaryPrimitives.WriteDoubleBigEndian(bytes, field.GetDouble());
                writer.Write("G"u8);
                writer.Write(bytes);
                break;
            case JsonValueKind.String: Text(writer, field.GetString()!); break;
            case JsonValueKind.True: writer.Write((byte)0x88); break;
            case JsonValueKind.False: writer.Write((byte)0x89); break;
            default: throw new InvalidDataException("Expected scalar configuration fields.");
        }
    }

    private static void Integer(BinaryWriter writer, long value)
    {
        writer.Write("J"u8);
        writer.Write(checked((int)value));
    }

    private static void Text(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        writer.Write("X"u8);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }
}
