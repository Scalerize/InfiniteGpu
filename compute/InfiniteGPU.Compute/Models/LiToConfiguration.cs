using System.Globalization;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Models;

/// <summary>Geometry of a voxel-conditioned Gaussian decoder. Dimensions are bound to checkpoint
/// tensors. The attention and output transforms are taken from the LiTo decoder specification.</summary>
public sealed partial record LiToConfiguration
{
    public const string Voxel = "pretrained_tokenizer.voxel_decoder.";
    public const string Point = "pretrained_tokenizer.gs_decoder.";
    public const string Volume = "ss_decoder.";
    public const string VoxelStack = Voxel + "net.encoder.blocks.";
    public const string PointStack = Point + "perceiver.blocks.";

    public int NumLatent { get; init; } = 8192;
    public int DimLatent { get; init; } = 32;
    public int Resolution { get; init; } = 16;
    public int VoxelWidth { get; init; } = 512;
    public int VoxelChannels { get; init; } = 8;
    public int VoxelAttention { get; init; } = 1024;
    public int VoxelHeads { get; init; } = 8;
    public int VoxelMlpWidth { get; init; } = 2048;
    public int VoxelFrequencies { get; init; } = 128;
    public int VoxelBlocks { get; init; } = 4;
    public int VoxelSelfLayers { get; init; } = 2;
    public int MiddleBlocks { get; init; } = 2;
    public int ResidualBlocks { get; init; } = 2;
    public int[] VolumeChannels { get; init; } = [512, 128, 32];
    public int PointBlocks { get; init; } = 6;
    public int PointSelfLayers { get; init; } = 2;
    public int PointWidth { get; init; } = 512;
    public int PointHeads { get; init; } = 8;
    public int PointMlpWidth { get; init; } = 2048;
    public int PointFrequencies { get; init; } = 32;
    public int HeadMlpWidth { get; init; } = 512;
    public float WindowSize { get; init; } = .25f;
    public float RegionScale { get; init; } = .05f;
    public float OpacityBias { get; init; } = .1f;
    public float Scale { get; init; } = .01f;
    public float MinimumScale { get; init; } = .001f;
    public int Expansion { get; init; } = 64;
    public int Harmonics { get; init; } = 16;

    [JsonIgnore] public int VolumeBlocks => checked(MiddleBlocks + VolumeChannels.Length * (ResidualBlocks + 1) - 1);
    [JsonIgnore] public int PointStart => checked(VoxelBlocks + VolumeBlocks);
    [JsonIgnore] public int BlockCount => checked(PointStart + PointBlocks + 1);
    [JsonIgnore] public int GridSize => checked(Resolution * (1 << (VolumeChannels.Length - 1)));
    [JsonIgnore] public int QueryCount => Cube(Resolution);
    [JsonIgnore] public int GridCells => Cube(GridSize);
    [JsonIgnore] public int ColourWidth => checked(1 + 3 * Harmonics);
    [JsonIgnore] public int VertexBytes => checked((14 + 3 * Harmonics) * sizeof(float));

    public void Validate()
    {
        if (NumLatent < 1 || DimLatent < 1 || Resolution < 1 || VoxelWidth < 1 || VoxelChannels < 1 ||
            VoxelBlocks < 1 || VoxelSelfLayers < 1 || VoxelAttention < 1 || VoxelHeads < 1 ||
            VoxelMlpWidth < 1 || VoxelFrequencies < 1 || PointMlpWidth < 1 || PointFrequencies < 1 || HeadMlpWidth < 1 ||
            VoxelAttention % VoxelHeads != 0 || VolumeChannels is not { Length: > 0 and < 31 } ||
            VolumeChannels.Any(c => c < 1) || MiddleBlocks < 0 || ResidualBlocks < 1 ||
            PointBlocks < 1 || PointSelfLayers < 1 || PointWidth < 1 || PointHeads < 1 ||
            PointWidth % PointHeads != 0 || Expansion < 1 || Harmonics < 1 ||
            !float.IsFinite(WindowSize) || WindowSize <= 0 || !float.IsFinite(RegionScale) || RegionScale <= 0 ||
            !float.IsFinite(OpacityBias) || !float.IsFinite(Scale) || Scale <= 0 ||
            !float.IsFinite(MinimumScale) || MinimumScale < 0)
            throw new InvalidDataException(TensorProgram.Incomplete);
        _ = checked(GridCells * Expansion);
        _ = checked((long)GridCells * Expansion * VertexBytes);
        _ = BlockCount;
    }

    /// <summary>Index relative to the beginning of the decoder. Excluded tensors belong to
    /// another component, for example training, surface encoding or a mesh-only head.</summary>
    public int BlockOf(string name)
    {
        if (name.StartsWith(VoxelStack, StringComparison.Ordinal)) return Index(VoxelStack, 0, VoxelBlocks);
        if (name.StartsWith(Voxel, StringComparison.Ordinal))
            return name.StartsWith(Voxel + "final_layer.", StringComparison.Ordinal) ? VoxelBlocks - 1 : 0;
        if (name.StartsWith(Volume + "middle_block.", StringComparison.Ordinal))
            return Index(Volume + "middle_block.", VoxelBlocks, MiddleBlocks);
        if (name.StartsWith(Volume + "blocks.", StringComparison.Ordinal))
            return Index(Volume + "blocks.", VoxelBlocks + MiddleBlocks, VolumeBlocks - MiddleBlocks);
        if (name.StartsWith(Volume + "input_layer.", StringComparison.Ordinal)) return VoxelBlocks;
        if (name.StartsWith(Volume + "out_layer.", StringComparison.Ordinal)) return PointStart - 1;
        if (name.StartsWith(PointStack, StringComparison.Ordinal)) return Index(PointStack, PointStart, PointBlocks);
        if (name.StartsWith(Point, StringComparison.Ordinal))
            return name.StartsWith(Point + "gs_output_", StringComparison.Ordinal) ? BlockCount - 1 : PointStart;
        return -1;

        int Index(string prefix, int start, int count)
        {
            var rest = name.AsSpan(prefix.Length);
            int dot = rest.IndexOf('.');
            if (dot <= 0 || !int.TryParse(rest[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                (uint)index >= (uint)count) throw new InvalidDataException(TensorProgram.Incomplete);
            return checked(start + index);
        }
    }

    public LiToGrid Grid(int index)
    {
        if ((uint)index >= (uint)VolumeBlocks) throw new ArgumentOutOfRangeException(nameof(index));
        int unit = index - MiddleBlocks;
        int level = unit < 0 ? 0 : unit / (ResidualBlocks + 1);
        bool expand = unit >= 0 && unit % (ResidualBlocks + 1) == ResidualBlocks;
        int input = checked(Resolution * (1 << level));
        return new(input, VolumeChannels[level], expand ? checked(2 * input) : input,
            VolumeChannels[expand ? level + 1 : level]);
    }

    private static int Cube(int n) => checked(n * n * n);
}

public readonly record struct LiToGrid(int InputSize, int InputChannels, int OutputSize, int OutputChannels)
{
    public bool Upsample => OutputSize != InputSize;
    public long InputElements => checked((long)InputSize * InputSize * InputSize * InputChannels);
    public long OutputElements => checked((long)OutputSize * OutputSize * OutputSize * OutputChannels);
}
