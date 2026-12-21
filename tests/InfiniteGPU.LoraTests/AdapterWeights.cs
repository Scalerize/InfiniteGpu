using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;

namespace InfiniteGPU.LoraTests;

/// <summary>Compare named weights independently of the placement and file headers.</summary>
internal static class AdapterWeights
{
    internal static float[] Read(AdapterSnapshot checkpoint)
    {
        var tensors = new SortedDictionary<string, float[]>(StringComparer.Ordinal);
        foreach (var file in checkpoint.Stages)
        {
            var length = checked((int)BinaryPrimitives.ReadInt64LittleEndian(file));
            using var metadata = JsonDocument.Parse(file.AsMemory(8, length));
            var payload = file.AsSpan(8 + length);
            var position = 0;
            foreach (var parameter in metadata.RootElement.EnumerateObject())
            {
                var offsets = parameter.Value.GetProperty("data_offsets");
                var start = offsets[0].GetInt32();
                var end = offsets[1].GetInt32();
                var shape = parameter.Value.GetProperty("shape").EnumerateArray().Select(v => v.GetInt32()).ToArray();
                if (start != position || end > payload.Length || end <= start || shape.Length != 2 ||
                    checked(shape[0] * shape[1] * sizeof(float)) != end - start || parameter.Value.GetProperty("dtype").GetString() != "F32")
                    throw new InvalidDataException("Malformed adapter tensor.");
                tensors.Add(parameter.Name, MemoryMarshal.Cast<byte, float>(payload[start..end]).ToArray());
                position = end;
            }
            if (position != payload.Length) throw new InvalidDataException("Trailing adapter data.");
        }
        var values = tensors.Values.SelectMany(x => x).ToArray();
        if (values.Length == 0 || !values.All(float.IsFinite)) throw new InvalidDataException("Invalid checkpoint.");
        return values;
    }

    internal static double Compare(float[] expected, float[] actual, double tolerance)
    {
        if (expected.Length != actual.Length) throw new InvalidDataException("Wrong number of adapter weights.");
        double error = 0;
        for (var i = 0; i < expected.Length; i++) error = Math.Max(error, Math.Abs((double)expected[i] - actual[i]));
        if (!double.IsFinite(error) || error > tolerance)
            throw new InvalidDataException($"Adapter mismatch {error} (maximum allowed {tolerance}).");
        return error;
    }

    internal static string Digest(float[] values) =>
        Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(values.AsSpan())));
}
