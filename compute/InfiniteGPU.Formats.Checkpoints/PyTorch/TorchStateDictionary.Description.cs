using System.Buffers;
using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

internal sealed partial class TorchStateDictionary
{
    // Permit only bounded, declarative configuration data. Tensor descriptors, constructors,
    // paths to other checkpoints and training state are never executed or dereferenced.
    private static JsonElement? ReadDescription(Table root, int length, CancellationToken ct)
    {
        if (!root.ContainsKey("hyper_parameters") && !root.ContainsKey("config") && !root.ContainsKey("release")) return null;
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        var path = new HashSet<object>(ReferenceEqualityComparer.Instance);
        int remaining = length;
        writer.WriteStartObject();
        foreach (var (key, value) in root)
        {
            if (key is not ("hyper_parameters" or "config" or "release")) continue;
            writer.WritePropertyName(key);
            Write(value);
        }
        writer.WriteEndObject();
        writer.Flush();
        using var json = JsonDocument.Parse(buffer.WrittenMemory);
        return json.RootElement.Clone();

        void Write(object value)
        {
            if (--remaining < 0 || path.Count >= 60 || !path.Add(value)) throw Invalid();
            if ((remaining & 255) == 0) ct.ThrowIfCancellationRequested();
            switch (value)
            {
                case string text:
                    remaining -= text.Length;
                    if (remaining < 0) throw Invalid();
                    writer.WriteStringValue(text);
                    break;
                case bool flag: writer.WriteBooleanValue(flag); break;
                case long number: writer.WriteNumberValue(number); break;
                case double number when double.IsFinite(number): writer.WriteNumberValue(number); break;
                case Table table:
                    writer.WriteStartObject();
                    foreach (var (key, entry) in table)
                    {
                        remaining -= key.Length;
                        if (remaining < 0) throw Invalid();
                        writer.WritePropertyName(key);
                        Write(entry);
                    }
                    writer.WriteEndObject();
                    break;
                case IReadOnlyList<object> list:
                    writer.WriteStartArray();
                    foreach (var entry in list) Write(entry);
                    writer.WriteEndArray();
                    break;
                default:
                    if (!ReferenceEquals(value, None)) throw Invalid();
                    writer.WriteNullValue();
                    break;
            }
            path.Remove(value);
        }
    }
}
