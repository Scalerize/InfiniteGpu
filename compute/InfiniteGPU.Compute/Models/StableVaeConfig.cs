namespace InfiniteGPU.Compute.Models;

public sealed record StableVaeConfig
{
    public required int[] BlockOutChannels { get; init; }
    public int LatentChannels { get; init; } = 4;
    public int LayersPerBlock { get; init; } = 1;
    public int NormNumGroups { get; init; } = 32;
    public double ScalingFactor { get; init; } = 0.18215;
    public double? ShiftFactor { get; init; }
    public int SpatialScale => BlockOutChannels.Length is > 0 and < 32 ? 1 << (BlockOutChannels.Length - 1)
        : throw new InvalidDataException("Invalid VAE resolution hierarchy.");
}
