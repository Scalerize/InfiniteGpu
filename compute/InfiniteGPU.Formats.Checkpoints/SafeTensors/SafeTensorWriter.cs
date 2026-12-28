using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

internal static class SafeTensorWriter
{
    internal static byte[] Header(IReadOnlyList<WeightSlice> weights)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            GgmlRows.Write(json, weights);
            long position = 0;
            foreach (var weight in weights)
            {
                json.WriteStartObject(weight.Name);
                json.WriteString("dtype", weight.DType);
                json.WriteStartArray("shape");
                foreach (long d in weight.Dimensions) json.WriteNumberValue(d);
                json.WriteEndArray();
                json.WriteStartArray("data_offsets");
                json.WriteNumberValue(position);
                position = checked(position + weight.Length);
                json.WriteNumberValue(position);
                json.WriteEndArray();
                json.WriteEndObject();
            }
            json.WriteEndObject();
        }
        int size = checked((buffer.WrittenCount + 7) & ~7);
        var result = new byte[checked(size + 8)];
        BinaryPrimitives.WriteInt64LittleEndian(result, size);
        buffer.WrittenSpan.CopyTo(result.AsSpan(8));
        result.AsSpan(8 + buffer.WrittenCount).Fill((byte)' ');
        return result;
    }
}
