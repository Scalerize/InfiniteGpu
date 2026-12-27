using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed record LtxVideoSettings
{
    [JsonPropertyName("_class_name")] public string? Kind { get; init; }
    public int LatentChannels { get; init; }
    public int OutChannels { get; init; }
    public int PatchSize { get; init; }
    public int PatchSizeT { get; init; }
    public int[] DecoderBlockOutChannels { get; init; } = [];
    public int[] DecoderLayersPerBlock { get; init; } = [];
    public bool[] DecoderInjectNoise { get; init; } = [];
    public bool[] DecoderSpatioTemporalScaling { get; init; } = [];
    public bool DecoderCausal { get; init; } = true;
    public string DecoderSpatialPaddingMode { get; init; } = "reflect";
    public bool TimestepConditioning { get; init; }
    public string[] UpsampleType { get; init; } = [];
    public int[] UpsampleFactor { get; init; } = [];
    public bool[] UpsampleResidual { get; init; } = [];
    public int SpatialCompressionRatio { get; init; }
    public int TemporalCompressionRatio { get; init; }
    public double ScalingFactor { get; init; } = 1;

    internal void Validate(SubpixelVideo measured)
    {
        int n = measured.Levels.Length;
        if (Kind != "AutoencoderKLLTX2Video" || LatentChannels != measured.LatentChannels ||
            OutChannels != 3 || PatchSize != measured.Patch || PatchSizeT != 1 || TimestepConditioning ||
            DecoderSpatialPaddingMode is not ("zeros" or "reflect") ||
            DecoderBlockOutChannels?.Length != n || DecoderLayersPerBlock?.Length != n + 1 ||
            DecoderSpatioTemporalScaling?.Length != n || DecoderInjectNoise?.Length != n + 1 ||
            DecoderInjectNoise.Any(x => x) || DecoderSpatioTemporalScaling.Any(x => !x) ||
            UpsampleFactor?.Length != n || UpsampleResidual?.Length != n || UpsampleType?.Length != n ||
            SpatialCompressionRatio != measured.SpatialScale || TemporalCompressionRatio != measured.TemporalScale ||
            !double.IsFinite(ScalingFactor) || ScalingFactor <= 0 ||
            DecoderBlockOutChannels[^1] != measured.Width || DecoderLayersPerBlock[^1] != measured.Residuals)
            throw new NotSupportedException("Incompatible subpixel video decoder.");
        int channels = measured.Width;
        for (int i = 0; i < n; ++i)
        {
            int j = n - i - 1;
            var level = measured.Levels[i];
            string kind = level.Spatial == 1 ? "temporal" : level.Temporal == 1 ? "spatial" : "spatiotemporal";
            if (UpsampleType[i] != kind || DecoderLayersPerBlock[j] != level.Residuals ||
                DecoderBlockOutChannels[j] != channels || (long)level.Channels * UpsampleFactor[j] != channels ||
                UpsampleResidual[j] && channels % (level.Spatial * level.Spatial * level.Temporal) != 0)
                throw new NotSupportedException("Incompatible subpixel video decoder stage.");
            channels = level.Channels;
        }
    }
}
