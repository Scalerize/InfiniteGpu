using System.Globalization;
using System.Text.Json;

namespace InfiniteGPU.Compute.Planning;

/// <summary>One masked depth pass reveals a group of discrete codebooks, independently of text decoding.</summary>
public sealed record HybridCodeGeometry(HybridGeometry Depth, int Codebooks, int CodebookSize, int Eos,
    int TextWidth, string Schedule)
{
    public static HybridCodeGeometry Read(JsonElement config)
    {
        var depth = HybridGeometry.Read(config.GetProperty("depth_config"));
        int books = config.GetProperty("num_codebooks").GetInt32();
        int size = config.GetProperty("codebook_size").GetInt32();
        int eos = config.GetProperty("audio_eos_code").GetInt32();
        int width = config.GetProperty("text_config").GetProperty("hidden_size").GetInt32();
        int[] passes = config.GetProperty("maskgit_schedule").EnumerateArray().Select(p => p.GetInt32()).ToArray();
        if (depth.Axial || depth.Operators.Any(op => op != 'f') || books < 1 || books > depth.Positions ||
            size < 2 || width < 1 || eos < 0 || eos >= size || passes.Any(n => n < 1) || passes.Sum() != books ||
            (long)books * Math.Max(size, depth.Width) > int.MaxValue)
            throw new InvalidDataException("Invalid depth codebook configuration.");
        return new(depth, books, size, eos, width, CodebookDimensions.Encode(passes));
    }

    public int[] Passes() => CodebookDimensions.Decode(Schedule);
}

// A lease must compare equal after a JSON round trip, including its variable-length dimension lists.
internal static class CodebookDimensions
{
    internal static string Encode(int[] values) =>
        string.Join(',', values.Select(n => n.ToString(CultureInfo.InvariantCulture)));

    internal static int[] Decode(string value) =>
        Array.ConvertAll(value.Split(','), n => int.Parse(n, NumberStyles.None, CultureInfo.InvariantCulture));
}
