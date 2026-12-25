using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

public readonly record struct WindowScale(int Height, int Width);
public sealed record WindowLevel(int Block, string? Norm);

/// <summary>Continuous relative bias uses a learned projection of signed offsets in the
/// pretraining grid. Discrete bias uses a lookup table. Only backbone exports collect levels.</summary>
public sealed record WindowImage(int Width, int Classes, bool Direct, bool PositionTable, WindowLevel[]? Outputs,
    int[]? BiasChannels, WindowScale[]? Pretrained)
{
    [JsonIgnore] public bool Continuous => BiasChannels != null;
}

public sealed partial record WindowGeometry
{
    public WindowImage? Image { get; init; }
    [JsonIgnore] public bool Pyramid => Image?.Outputs != null;
    [JsonIgnore] public int ImageBlocks => checked(Depth + (Pyramid ? 1 : 2));
    [JsonIgnore] public WindowProjectionNames Projections => new(Image?.Direct == true);

    public void ValidateImage()
    {
        if (Image is not { } image) return;
        if (Acoustic || Root == null || Resolution < 1 || image.Width < 1 || StrideX < 1 || StrideY < 1 ||
            Window < 1 || image.Classes < 0 || Depths is not { Length: > 0 } ||
            Channels?.Length != Depths.Length || Heads?.Length != Depths.Length || Expansions?.Length != Depths.Length ||
            image.Continuous && (image.BiasChannels?.Length != Depths.Length || image.Pretrained?.Length != Depths.Length))
            throw Invalid();
        for (int i = 0; i < Depths.Length; ++i)
        {
            if (Depths[i] < 1 || Channels[i] < 1 || Heads[i] < 1 || Channels[i] % Heads[i] != 0 || Expansions[i] < 1)
                throw Invalid();
            if (image.Continuous && (image.BiasChannels![i] < 1 || image.Pretrained![i].Height is < 0 or 1 ||
                image.Pretrained[i].Width is < 0 or 1)) throw Invalid();
        }
        if (image.Outputs is { } outputs)
        {
            if (image.Classes != 0 || outputs.Length == 0) throw Invalid();
            int previous = -1;
            foreach (var level in outputs)
            {
                if (level.Block <= previous || level.Norm is "" || !image.Continuous && level.Norm == null ||
                    level.Block != 0 && !Enumerable.Range(0, Depths.Length).Any(i => EndOf(i) == level.Block))
                    throw Invalid();
                previous = level.Block;
            }
        }
        _ = checked(Height * Width);
        _ = checked(Window * Window);
        static InvalidDataException Invalid() => new("Invalid windowed image layout.");
    }

    private int EndOf(int level) => checked(Index(level) + Depths[level] - 1);

    public int ImageBlock(string name)
    {
        if (Image is not { } image) throw new InvalidDataException("Missing image geometry.");
        if (name.EndsWith(".relative_position_index", StringComparison.Ordinal) ||
            name.EndsWith(".relative_coords_table", StringComparison.Ordinal)) return PipelineNetwork.Unused;
        if (name.StartsWith(Root + "embeddings.", StringComparison.Ordinal))
            return name.EndsWith(".mask_token", StringComparison.Ordinal) ? PipelineNetwork.Unused : 0;
        if (name.StartsWith(Groups, StringComparison.Ordinal) && PipelineNetwork.Layer(name, Groups) is int group)
        {
            if ((uint)group >= (uint)Depths.Length) throw new InvalidDataException("Unknown window stage.");
            int block = PipelineNetwork.Layer(name, ".blocks.") is int index
                ? index < Depths[group] ? checked(Index(group) + index) : throw new InvalidDataException("Unknown window layer.")
                : EndOf(group) < Depth ? EndOf(group) : PipelineNetwork.Unused;
            return block <= Depth ? block : PipelineNetwork.Unused;
        }
        foreach (var level in image.Outputs ?? [])
            if (level.Norm != null && name.StartsWith(level.Norm + ".", StringComparison.Ordinal)) return level.Block;
        if (!Pyramid && (name.StartsWith(Root + "layernorm.", StringComparison.Ordinal) ||
            image.Classes > 0 && name.StartsWith("classifier.", StringComparison.Ordinal))) return ImageBlocks - 1;
        return PipelineNetwork.Unused;
    }

    public ImageFeatureShape After(int block, bool beforeMerge = false)
    {
        if ((uint)block > (uint)Depth) throw new ArgumentOutOfRangeException(nameof(block));
        int group = 0, h = Height, w = Width;
        while (group + 1 < Depths.Length && EndOf(group) < Depth &&
            (beforeMerge ? EndOf(group) < block : EndOf(group) <= block))
        {
            h = (h - 1) / 2 + 1;
            w = (w - 1) / 2 + 1;
            ++group;
        }
        return new(h, w, Channels[group]);
    }

    public int Side(int height, int width) => Pyramid && Image?.Continuous == false
        ? Window : Math.Min(Window, Math.Min(height, width));

    public long ImageTransferBytes(int block)
    {
        if ((uint)block >= (uint)ImageBlocks) throw new ArgumentOutOfRangeException(nameof(block));
        if (block == ImageBlocks - 1) return 0;
        long bytes = checked(37L + After(block).Elements * sizeof(float));
        foreach (var level in Image?.Outputs ?? [])
        {
            if (level.Block > block) break;
            bytes = checked(bytes + 24L + After(level.Block, beforeMerge: true).Elements * sizeof(float));
        }
        return bytes;
    }
}
