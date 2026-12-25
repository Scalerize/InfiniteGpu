using System.Text.Json;

namespace InfiniteGPU.Compute.Speech;

/// <summary>HiFi-GAN geometry shared by the planner and the offline decoder.</summary>
public record VocoderConfiguration
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public int UpsampleInitialChannel { get; init; } = 512;
    public int FlowSize { get; init; } = 192;
    public int PriorEncoderNumFlows { get; init; } = 4;
    public int PriorEncoderNumWavenetLayers { get; init; } = 4;
    public int WavenetDilationRate { get; init; } = 1;
    public int WavenetKernelSize { get; init; } = 5;
    public int[] UpsampleRates { get; init; } = [8, 8, 2, 2];
    public int[] UpsampleKernelSizes { get; init; } = [16, 16, 4, 4];
    public int[] ResblockKernelSizes { get; init; } = [3, 7, 11];
    public int[][] ResblockDilationSizes { get; init; } = [[1, 3, 5], [1, 3, 5], [1, 3, 5]];

    public int Hop => UpsampleRates.Aggregate(1, (a, b) => checked(a * b));

    internal static VocoderConfiguration Read(JsonElement config) =>
        config.Deserialize<VocoderConfiguration>(Options) ?? throw new InvalidDataException("Missing vocoder.");

    public VocoderGeometry Geometry()
    {
        if (UpsampleRates.Length == 0 || UpsampleRates.Length != UpsampleKernelSizes.Length ||
            ResblockKernelSizes.Length == 0 || ResblockKernelSizes.Length != ResblockDilationSizes.Length ||
            FlowSize <= 0 || FlowSize % 2 != 0 || PriorEncoderNumFlows < 0 || PriorEncoderNumWavenetLayers < 1 ||
            WavenetDilationRate < 1 || WavenetKernelSize < 1 || WavenetKernelSize % 2 == 0)
            throw new InvalidDataException("Invalid vocoder dimensions.");
        checked
        {
            // Sum the radii of every serial convolution, take the largest of the parallel residual paths.
            int residual = 0;
            for (int i = 0; i < ResblockKernelSizes.Length; i++)
            {
                int width = ResblockKernelSizes[i];
                var dilations = ResblockDilationSizes[i];
                if (width <= 0 || width % 2 == 0 || dilations.Length == 0 || dilations.Any(d => d < 1))
                    throw new InvalidDataException("Invalid residual block.");
                residual = Math.Max(residual, (width / 2) * (dilations.Sum() + dilations.Length));
            }

            int afterProjection = PriorEncoderNumFlows + 1;
            var bands = new VocoderBand[afterProjection + 1 + UpsampleRates.Length];
            int channels = UpsampleInitialChannel, frames = 1, peak = channels;
            for (int i = 0; i < UpsampleRates.Length; i++)
            {
                channels /= 2;
                if (channels < 1) throw new InvalidDataException("Invalid vocoder channel count.");
                frames *= UpsampleRates[i];
                peak = Math.Max(peak, frames * channels);
                bands[afterProjection + 1 + i] = new(channels, frames, 0,
                    Math.Max(ResblockKernelSizes.Max(), UpsampleKernelSizes[i]));
            }
            // Work backwards. Context consumed by a level never crosses its outgoing boundary.
            int margin = 3; // Seven-tap output projection.
            for (int i = UpsampleRates.Length - 1; i >= 0; i--)
            {
                int stride = UpsampleRates[i], padding = UpsampleKernelSizes[i] - stride;
                if (stride <= 0 || padding < 0 || padding % 2 != 0)
                    throw new InvalidDataException("Unsupported vocoder padding.");
                if (i + 1 < UpsampleRates.Length)
                {
                    int index = afterProjection + 1 + i;
                    bands[index] = bands[index] with { Margin = margin };
                }
                margin = (margin + residual + padding / 2 + stride - 1) / stride;
            }
            bands[afterProjection] = new(UpsampleInitialChannel, 1, margin, 7);
            margin += 3; // Seven-tap input projection.
            int dilationSum = PriorEncoderNumWavenetLayers;
            if (WavenetDilationRate > 1)
            {
                dilationSum = 1;
                for (int i = 1; i < PriorEncoderNumWavenetLayers; ++i)
                    dilationSum = 1 + dilationSum * WavenetDilationRate;
            }
            int radius = WavenetKernelSize / 2 * dilationSum;
            for (int i = 0; i <= PriorEncoderNumFlows; ++i)
                bands[i] = new(FlowSize, 1, margin + (PriorEncoderNumFlows - i) * radius, WavenetKernelSize);
            return new(margin, peak, ResblockKernelSizes.Max()) { Bands = bands, Residuals = ResblockKernelSizes.Length };
        }
    }
}

public readonly record struct VocoderGeometry(int Margin, int ElementsPerFrame, int KernelWidth = 0)
{
    public VocoderBand[]? Bands { get; init; }
    public int Residuals { get; init; }
}
