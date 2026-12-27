using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Explicit, data-only layout when the author did not ship a PEFT configuration.
/// Projection transforms never select a method, a module to load, or a file on the worker.</summary>
public sealed record LowRankLayout(string File, string Prefix, string Scaling, double? Alpha = null,
    ProjectionMapping[]? Projections = null)
{
    internal void Validate()
    {
        if (File is not { Length: > 0 and <= 384 } || !HubClient.IsRepositoryPath(File) ||
            !File.EndsWith(".safetensors", StringComparison.Ordinal) ||
            Prefix == null || Prefix.Length > 256 || Prefix.Length > 0 && (!Prefix.EndsWith('.') ||
                !ProjectionMapping.Layer(Prefix[..^1])) ||
            Scaling is not ("baked" or "alphaOverRank") ||
            Alpha is { } a && (Scaling != "alphaOverRank" || !ValidScale(a)) ||
            Projections is { Length: 0 or > 4096 } || Projections?.Any(p => p == null || !p.IsValid()) == true)
            throw new InvalidDataException("Invalid low-rank adapter settings.");
    }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal byte[] Describe(SortedDictionary<string, double> scalars)
    {
        if (scalars.Count > 0 && Scaling == "baked" ||
            scalars.Count == 0 && Scaling == "alphaOverRank" && !Alpha.HasValue)
            throw new InvalidDataException("Check the adapter's per-layer alpha values or specify its scaling rule.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, format = "lora", Prefix, Scaling, Alpha,
            scalars = scalars.Count > 0 ? scalars : null, Projections
        }, Options);
        if (bytes.Length > 1 << 20) throw new InvalidDataException("Adapter settings are too large.");
        return bytes;
    }

    internal static bool ValidScale(double value) => value is > 0 and <= 3.4e38;
}

public sealed record ProjectionMapping(string Source, string[] Targets, int[]? Reshape = null,
    int[]? Transpose = null, int[]? Chunks = null)
{
    internal static bool Layer(string? value) =>
        value is { Length: > 0 and <= 1024 } && value.Split('.').All(
            part => part.Length > 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'));

    private static bool Permutation(int[] order) => order is { Length: > 0 and <= 64 } &&
        order.Order().SequenceEqual(Enumerable.Range(0, order.Length));

    internal bool IsValid() => Layer(Source) && Targets is { Length: > 0 and <= 64 } && Targets.All(Layer) &&
        (Reshape == null && Transpose == null || Reshape is { Length: > 0 and <= 8 } && Reshape.All(n => n > 0) &&
            Transpose != null && Reshape.Length == Transpose.Length && Permutation(Transpose)) &&
        (Chunks == null || Permutation(Chunks));
}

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
