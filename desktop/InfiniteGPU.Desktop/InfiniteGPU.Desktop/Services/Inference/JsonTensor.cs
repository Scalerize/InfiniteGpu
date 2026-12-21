using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.Desktop.Services.Inference;

internal static class JsonTensor
{
    // JsonDocument retains metadata for every number. Use binary tensors for larger inputs.
    internal const int MaximumJsonBytes = 16 * 1024 * 1024;

    internal static NamedOnnxValue Decode(string name, JsonElement value, int expectedType, int maxBytes, CancellationToken ct)
    {
        int type = expectedType;
        int[]? suppliedShape = null;
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (value.TryGetProperty("dtype", out var dtype))
            {
                type = dtype.GetString()?.ToLowerInvariant() switch
                {
                    "float32" or "float" => 1, "uint8" => 2, "int8" => 3, "uint16" => 4, "int16" => 5,
                    "int32" => 6, "int64" => 7, "bool" or "boolean" => 9, "float16" or "half" => 10,
                    "float64" or "double" => 11, "uint32" => 12, "uint64" => 13, "bfloat16" => 16,
                    _ => throw Invalid()
                };
            }
            if (value.TryGetProperty("shape", out var shapeValue))
            {
                int rank = shapeValue.GetArrayLength();
                if (rank > TensorLayout.MaxRank) throw Invalid();
                suppliedShape = new int[rank];
                int index = 0;
                foreach (var dimension in shapeValue.EnumerateArray()) suppliedShape[index++] = dimension.GetInt32();
            }
            value = value.GetProperty("data");
        }
        if (expectedType != 0 && type != expectedType) throw Invalid();

        var inferred = new List<int>();
        var first = value;
        while (first.ValueKind == JsonValueKind.Array)
        {
            inferred.Add(first.GetArrayLength());
            if (inferred[^1] == 0) break;
            first = first[0];
        }
        if (type == 0) type = first.ValueKind is JsonValueKind.False or JsonValueKind.True ? 9 : 1;
        var naturalShape = inferred.ToArray();
        var shape = suppliedShape ?? naturalShape;
        int count = TensorCodec.Count(shape);
        if (TensorCodec.Count(naturalShape) != count ||
            (naturalShape.Length > 1 && !naturalShape.AsSpan().SequenceEqual(shape))) throw Invalid();
        if (TensorLayout.Bytes(type, count) > maxBytes) throw TensorCodec.Oversize();

        return type switch
        {
            1 => Create(static n => Finite(n.GetSingle())),
            2 => Create(static n => n.GetByte()),
            3 => Create(static n => n.GetSByte()),
            4 => Create(static n => n.GetUInt16()),
            5 => Create(static n => n.GetInt16()),
            6 => Create(static n => n.GetInt32()),
            7 => Create(static n => n.GetInt64()),
            9 => Create(static n => n.GetBoolean()),
            10 => Create(static n => (Float16)Finite(n.GetSingle())),
            11 => Create(static n => n.GetDouble() is var d && double.IsFinite(d) ? d : throw Invalid()),
            12 => Create(static n => n.GetUInt32()),
            13 => Create(static n => n.GetUInt64()),
            16 => Create(static n => (BFloat16)Finite(n.GetSingle())),
            _ => throw Invalid()
        };

        NamedOnnxValue Create<T>(Func<JsonElement, T> convert)
        {
            var data = GC.AllocateUninitializedArray<T>(count);
            int i = 0;
            Visit(value, 0);
            if (i != count) throw Invalid();
            return NamedOnnxValue.CreateFromTensor(name, new DenseTensor<T>(data, shape));

            void Visit(JsonElement current, int axis)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                if (axis == naturalShape.Length)
                {
                    if (i >= count) throw Invalid();
                    data[i++] = convert(current);
                    return;
                }
                if (current.ValueKind != JsonValueKind.Array || current.GetArrayLength() != naturalShape[axis])
                    throw Invalid();
                foreach (var element in current.EnumerateArray()) Visit(element, axis + 1);
            }
        }
    }

    private static float Finite(float value) => float.IsFinite(value) ? value : throw Invalid();

    internal static byte[] Encode(OnnxInferenceOutput output, int maxBytes, CancellationToken ct)
    {
        using var buffer = new LimitedBuffer(Math.Min(maxBytes, MaximumJsonBytes));
        foreach (var block in Blocks(output, ct)) buffer.Write(block.Span);
        return buffer.ToArray();
    }

    // Blocks share a scratch buffer. Consume each one before requesting the next.
    internal static IEnumerable<ReadOnlyMemory<byte>> Blocks(OnnxInferenceOutput output, CancellationToken ct)
    {
        if (output.Data is not Array values || output.Dimensions is null ||
            values.Length != TensorCodec.Count(output.Dimensions)) throw Invalid();
        var buffer = new ArrayBufferWriter<byte>(65536);
        using var json = new Utf8JsonWriter(buffer);
        json.WriteStartObject();
        json.WriteString("dtype", output.ElementType);
        json.WritePropertyName("shape");
        JsonSerializer.Serialize(json, output.Dimensions);
        json.WriteStartArray("data");
        for (int start = 0; start < values.Length;)
        {
            ct.ThrowIfCancellationRequested();
            int end = start + Math.Min(2048, values.Length - start);
            WriteRange(json, output, start, end);
            start = end;
            json.Flush();
            yield return buffer.WrittenMemory;
            buffer.Clear();
        }
        json.WriteEndArray();
        json.WriteEndObject();
        json.Flush();
        yield return buffer.WrittenMemory;
    }

    private static void WriteRange(Utf8JsonWriter json, OnnxInferenceOutput output, int start, int end)
    {
        switch (output.Data)
        {
            case float[] a: Write(a, static (w, n) => w.WriteNumberValue(n)); break;
            case byte[] a when a.GetType() == typeof(byte[]): Write(a, static (w, n) => w.WriteNumberValue(n)); break;
            case sbyte[] a: Write(a, static (w, n) => w.WriteNumberValue(n)); break;
            case ushort[] a when a.GetType() == typeof(ushort[]): Write(a, static (w, n) => w.WriteNumberValue(n)); break;
            case short[] a: Write(a, static (w, n) => w.WriteNumberValue(n)); break;
            case int[] a when a.GetType() == typeof(int[]): Write(a, static (w, n) => w.WriteNumberValue(n)); break;
            case long[] a when a.GetType() == typeof(long[]): Write(a, static (w, n) => w.WriteNumberValue(n)); break;
            case bool[] a: Write(a, static (w, n) => w.WriteBooleanValue(n)); break;
            case Float16[] a: Write(a, static (w, n) => w.WriteNumberValue((float)n)); break;
            case double[] a: Write(a, static (w, n) => w.WriteNumberValue(n)); break;
            case uint[] a: Write(a, static (w, n) => w.WriteNumberValue(n)); break;
            case ulong[] a: Write(a, static (w, n) => w.WriteNumberValue(n)); break;
            case BFloat16[] a: Write(a, static (w, n) => w.WriteNumberValue((float)n)); break;
            default: throw Invalid();
        }
        void Write<T>(T[] data, Action<Utf8JsonWriter, T> write)
        {
            for (int i = start; i < end; i++) write(json, data[i]);
        }
    }

    private static InvalidDataException Invalid() =>
        new("Invalid JSON tensor. Check dtype, shape and rectangular numeric or boolean data.");
}
