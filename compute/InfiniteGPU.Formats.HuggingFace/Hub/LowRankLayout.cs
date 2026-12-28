using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    // Coalesce consecutive scalars only. A gap may contain a matrix, so it is never fetched.
    private async Task<byte[]> DescribeLayoutAsync(LowRankLayout layout, Uri address, long size,
        ICollection<WeightSlice> entries, int budget, CancellationToken ct)
    {
        var alphas = entries.Where(s => s.Name.EndsWith(".alpha", StringComparison.Ordinal))
            .OrderBy(s => s.Offset).ToArray();
        if (alphas.Length > 4096 || alphas.Any(s => s.Ggml.HasValue || s.Dimensions is not ([] or [1]) ||
            s.Length != (s.DType switch { "F16" or "BF16" => 2, "F32" => 4, "F64" => 8, _ => -1 })) ||
            alphas.Sum(s => s.Length) > budget)
            throw new InvalidDataException("Invalid adapter scalar table.");
        var scalars = new SortedDictionary<string, double>(StringComparer.Ordinal);
        for (int i = 0, reads = 0; i < alphas.Length;)
        {
            if (++reads > 1024) throw new InvalidDataException("Too many separate scalar ranges.");
            long start = alphas[i].Offset, end = start;
            int first = i;
            do { end += alphas[i++].Length; } while (i < alphas.Length && alphas[i].Offset == end);
            var buffer = new byte[checked((int)(end - start))];
            await ReadRangeAsync(address, start, buffer, size, ct);
            for (int j = first; j < i; j++)
            {
                var entry = alphas[j];
                var bytes = buffer.AsSpan((int)(entry.Offset - start), (int)entry.Length);
                double number = entry.DType switch
                {
                    "F16" => (double)BinaryPrimitives.ReadHalfLittleEndian(bytes),
                    "BF16" => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadUInt16LittleEndian(bytes) << 16),
                    "F32" => BinaryPrimitives.ReadSingleLittleEndian(bytes),
                    _ => BinaryPrimitives.ReadDoubleLittleEndian(bytes)
                };
                if (!LowRankLayout.ValidScale(number)) throw new InvalidDataException("Invalid adapter alpha.");
                scalars.Add(entry.Name, number);
            }
        }
        byte[] config = layout.Describe(scalars);
        if (config.Length + alphas.Sum(a => a.Length) > budget) throw new InvalidDataException("Adapter metadata too large.");
        return config;
    }
}
