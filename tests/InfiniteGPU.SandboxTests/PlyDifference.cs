using System.Runtime.InteropServices;
using System.Security.Cryptography;

/// <summary>Explain a failed binary comparison with the stored native reference.
/// A numerical comparison never replaces the exact digest assertion.</summary>
internal static class PlyDifference
{
    internal static string Describe(string fixture, ReadOnlySpan<byte> expected, Stream output)
    {
        string path = Path.Combine(fixture, "result.bin");
        if (!File.Exists(path)) return "Missing native PLY.";
        using var source = File.OpenRead(path);
        if (!expected.SequenceEqual(SHA256.HashData(source))) return "The recorded native PLY changed.";
        if (source.Length != output.Length) return $"Different PLY lengths {source.Length} and {output.Length}.";
        source.Position = output.Position = 0;
        ReadOnlySpan<byte> marker = "end_header\n"u8;
        int match = 0;
        while (match < marker.Length)
        {
            int current = source.ReadByte();
            if (current < 0 || current != output.ReadByte()) return "Different PLY headers.";
            match = current == marker[match] ? match + 1 : current == marker[0] ? 1 : 0;
        }
        if ((source.Length - source.Position) % sizeof(float) != 0) return "Invalid binary PLY payload.";
        var left = new float[16384];
        var right = new float[left.Length];
        long changed = 0, count = 0, first = -1;
        double error = 0, norm = 0, max = 0;
        while (source.Position < source.Length)
        {
            int length = (int)Math.Min(left.Length, (source.Length - source.Position) / sizeof(float));
            source.ReadExactly(MemoryMarshal.AsBytes(left.AsSpan(0, length)));
            output.ReadExactly(MemoryMarshal.AsBytes(right.AsSpan(0, length)));
            for (int i = 0; i < length; ++i)
            {
                if (!float.IsFinite(left[i]) || !float.IsFinite(right[i])) return "Non-finite PLY field.";
                double delta = (double)right[i] - left[i];
                if (delta != 0)
                {
                    if (changed++ == 0) first = count + i;
                    max = Math.Max(max, Math.Abs(delta));
                    error += delta * delta;
                }
                norm += (double)left[i] * left[i];
            }
            count += length;
        }
        return $"Identical PLY layout, {changed}/{count} fields differ from index {first}. " +
            $"Max {max:G6}, RMS {Math.Sqrt(error / count):G6}, rel L2 {Math.Sqrt(error / norm):G6}.";
    }
}
