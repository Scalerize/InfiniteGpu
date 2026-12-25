using System.Text.Json;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

/// <summary>One overlap embedding and a variable number of reduced-attention blocks per resolution.</summary>
public sealed record SpatialPyramid(int[] Depths, int[] Channels, int[] Strides, int[] Reductions, int[] Heads,
    int[] Expansions, int Fusion, int Classes, int Height, int Width)
{
    // Older pinned descriptors did not distinguish a standalone classifier
    // from a feature-only encoder. They retained a terminal block for both.
    public int? ClassificationChannels { get; init; }
    internal bool Terminal => Fusion > 0 || ClassificationChannels != 0;
    internal int Blocks => checked(Depths.Length + Depths.Sum() + (Terminal ? 1 : 0));

    internal static PipelineNetwork Read(JsonElement config)
    {
        int[] Values(string key) => config.GetProperty(key).EnumerateArray().Select(v =>
            v.GetInt32() is int n && n > 0 ? n : throw new InvalidDataException("Invalid pyramid level.")).ToArray();
        int[] depths = Values("depths");
        int[] channels = Values("hidden_sizes");
        int[] heads = Values("num_attention_heads");
        var geometry = new SpatialPyramid(depths, channels, Values("strides"), Values("sr_ratios"), heads,
            Values("projection_sizes"), config.GetProperty("fusion_width").GetInt32(),
            config.GetProperty("output_channels").GetInt32(), 512, 512)
        {
            ClassificationChannels = config.TryGetProperty("classification_channels", out var labels) ? labels.GetInt32() : null
        };
        if (depths.Length == 0 || channels.Length != depths.Length || heads.Length != depths.Length ||
            geometry.Strides.Length != depths.Length || geometry.Reductions.Length != depths.Length ||
            geometry.Expansions.Length != depths.Length || geometry.ClassificationChannels is < 0 ||
            geometry.Fusion < 0 || geometry.Classes < 0 || (geometry.Fusion > 0) != (geometry.Classes > 0))
            throw new InvalidDataException("Invalid pyramid dimensions.");
        return new(PipelineFamily.Pyramid, geometry.Blocks - 2, channels.Max(), geometry.Expansions.Max(), heads.Max(),
            geometry.Height * geometry.Width, Pyramid: geometry);
    }

    internal int Index(int level)
    {
        if ((uint)level >= Depths.Length) throw new InvalidDataException("Invalid resolution index.");
        int start = level;
        foreach (int previous in Depths.AsSpan(0, level)) start = checked(start + previous);
        return start;
    }

    public long TransferBytes(int block)
    {
        if ((uint)block >= (uint)Blocks) throw new ArgumentOutOfRangeException(nameof(block));
        if (block == Blocks - 1) return 0;
        checked
        {
            long height = Height, width = Width;
            // One IGPA frame, the source dimensions and one or more NCHW maps.
            long previous = 33;
            int end = 0;
            for (int i = 0; i < Depths.Length; ++i)
            {
                height = (height - 1) / Strides[i] + 1;
                width = (width - 1) / Strides[i] + 1;
                long map = 24 + height * width * Channels[i] * sizeof(float);
                end += 1 + Depths[i];
                if (block < end) return previous + map;
                if (Fusion > 0) previous += map;
            }
        }
        throw new InvalidDataException("Unknown pyramid block.");
    }

    public long[] Workspace(int sourcePixels, long binaryBytes, int tile = int.MaxValue)
    {
        if (sourcePixels < 1 || binaryBytes < 0 || tile < 1) throw new InvalidDataException("Invalid pyramid budget.");
        checked
        {
            long height = Height, width = Width, previous = 0, retained = 0, first = 0;
            var bytes = new long[Blocks];
            for (int i = 0; i < Depths.Length; ++i)
            {
                int start = Index(i);
                height = (height + Strides[i] - 1) / Strides[i];
                width = (width + Strides[i] - 1) / Strides[i];
                long tokens = height * width;
                long vectors = tokens * Channels[i];
                if (i == 0) first = tokens;
                long context = height / Reductions[i] * (width / Reductions[i]);
                if (context == 0) throw new InvalidDataException("Input is smaller than the reduction kernel.");
                bytes[start] = sizeof(float) * (retained + 3 * vectors + previous);
                long attention = 10 * vectors + 2L * Heads[i] * Math.Min(tile, tokens) * context;
                long projection = 5 * vectors + 4 * tokens * Expansions[i];
                Array.Fill(bytes, sizeof(float) * (retained + Math.Max(attention, projection)), start + 1, Depths[i]);
                previous = vectors;
                if (Fusion > 0) retained += vectors;
            }
            bytes[0] += binaryBytes + sizeof(float) * (sourcePixels + 12L * Height * Width);
            if (!Terminal) bytes[^1] = Math.Max(bytes[^1], FeatureMatrixFile.Workspace(previous, Channels[^1], 3));
            else
            {
                // The final argmax is reduced one channel at a time at the source resolution.
                long mask = first * (2L * Depths.Length * Fusion + Classes) + (Fusion > 0 ? 5L * sourcePixels : 0);
                bytes[^1] = sizeof(float) * (retained + 2 * previous + Math.Max(mask, 4L * ClassificationChannels.GetValueOrDefault()));
            }
            return bytes;
        }
    }
}
