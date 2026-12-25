using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

/// <summary>A rectangular grid of learned patch positions, followed by local folding and a two-layer projector.</summary>
public sealed record FoldedPatches(string Stem, string Projector, int PositionSide, int Patch, int Merge,
    int Layers, int Width, int Expansion, int Heads, double Epsilon, string Activation,
    int ProjectorWidth, int TextWidth, bool Normalize, double ProjectorEpsilon, string ProjectorActivation,
    ImageTiling Sampling)
{
    [JsonIgnore] public int Blocks => checked(Layers + 2);

    internal FoldedPatches WithProcessor(JsonElement source)
    {
        if (source.TryGetProperty("image_processor", out var image)) source = image;
        if (source.TryGetProperty("encoder_patch_size", out var patch) && patch.GetInt32() != Patch ||
            source.TryGetProperty("downsample_factor", out var merge) && merge.GetInt32() != Merge)
            throw new InvalidDataException(TensorProgram.Incomplete);
        return this with { Sampling = ImageTiling.Read(source, checked(Patch * Merge), Sampling.MaxTokens, Sampling) };
    }

    internal int BlockOf(string name)
    {
        if (name.StartsWith(Stem + "embeddings.", StringComparison.Ordinal)) return 0;
        if (PipelineNetwork.Layer(name, Stem + "encoder.layers.") is { } visual)
            return (uint)visual < Layers ? visual + 1 : throw new InvalidDataException(TensorProgram.Incomplete);
        if (name.StartsWith(Stem + "post_layernorm.", StringComparison.Ordinal) ||
            name.StartsWith(Projector + ".", StringComparison.Ordinal)) return Blocks - 1;
        return PipelineNetwork.Unused;
    }

    public HybridVisionBounds Measure(ImageGrid grid)
    {
        checked
        {
            int crops = grid.Tiles > 1 ? grid.Tiles : 0;
            int overview = crops == 0 || grid.Thumbnail ? grid.Height / Patch * (grid.Width / Patch) : 0;
            int crop = crops == 0 ? 0 : Sampling.TileSize / Patch * (Sampling.TileSize / Patch);
            return new(Math.Max(overview, crop), grid.Count, overview + (long)crops * crop);
        }
    }

    public HybridVisionBounds MaxGrid(int maxPixels, int maxSide, HybridVisionBounds input = default)
    {
        if (Sampling.TileSize <= 0) throw new InvalidDataException(TensorProgram.Incomplete);
        var ceiling = ProcessorBounds(maxPixels, maxSide);
        if (input == default) return ceiling;
        if (input.GroupRows <= 0 || input.Groups <= 0 || input.TotalRows < input.GroupRows ||
            !ceiling.Contains(input)) throw new InvalidDataException("Invalid image grid reservation.");
        return input;
    }

    private HybridVisionBounds ProcessorBounds(int maxPixels, int maxSide)
    {
        checked
        {
            long capacity = Math.Min((long)maxSide * maxSide, maxPixels);
            int images = Math.Min(Sampling.MaxTokens, (int)(capacity / Sampling.Factor / Sampling.Factor));
            if (images < 1) throw new InvalidDataException("A patch group exceeds the available resolution.");
            int tiles = Math.Min(Sampling.MaxTiles, maxPixels / Sampling.TileSize / Sampling.TileSize);
            tiles = (int)Math.Min(tiles, (long)(maxSide / Sampling.TileSize) * (maxSide / Sampling.TileSize));
            int area = Merge * Merge;
            if (tiles <= 1) return new(images * area, 1, (long)images * area);
            long total = (long)tiles * Sampling.TileTokens + (Sampling.Thumbnail ? images : 0);
            return new(Math.Max(images, Sampling.TileTokens) * area, tiles + (Sampling.Thumbnail ? 1 : 0),
                Math.Max(images, total) * area);
        }
    }

    internal long[] Workspace(HybridVisionBounds bounds, int sourcePixels, int tile, long binaryBytes)
    {
        checked
        {
            long n = bounds.GroupRows, state = n * Width;
            long rows = Math.Min(n, tile), pixels = n * Patch * Patch;
            var bytes = new long[Blocks];
            // The antialias filters are separable. Each axis uses at most two taps per
            // upsampled position or two per source position when reducing the grid.
            long positions = 4L * PositionSide + 32 * (n + 1);
            long canvas = bounds.Groups > 1 ? bounds.TotalRows * Patch * Patch : 0;
            bytes[0] = binaryBytes + 8L * sourcePixels + 4 * canvas +
                (9 * pixels + 3 * state + positions) * sizeof(float);
            long attention = 2L * rows * n * Heads;
            long ff = rows * (4L * Expansion + 3L * Width);
            Array.Fill(bytes, (10 * state + Math.Max(attention, ff)) * sizeof(float), 1, Layers);
            long merged = n / Merge / Merge;
            bytes[^1] = (5 * state + merged * TextWidth +
                Math.Min(merged, tile) * (4L * ProjectorWidth + 2L * TextWidth)) * sizeof(float);
            return bytes;
        }
    }

    internal long TransferBytes(int block, HybridVisionBounds bounds)
    {
        bool projected = block == Blocks - 1;
        long rows = projected ? bounds.TotalRows / Merge / Merge : bounds.TotalRows;
        // Two additional integers describe the tile grid for a split source image.
        int header = bounds.Groups == 1 ? 52 : 60;
        return checked(9L + (long)header * bounds.Groups + rows * (projected ? TextWidth : Width) * sizeof(float));
    }
}
