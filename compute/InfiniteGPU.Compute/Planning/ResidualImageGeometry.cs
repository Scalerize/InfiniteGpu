using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    public ResidualImageGeometry? ResidualImage { get; init; }
}

/// <summary>A residual branch and its shortcut share the same input and form one schedulable unit.</summary>
public sealed record ResidualImageUnit(string Prefix, int Stride, int Inner, int Channels)
{
    public bool? Bottleneck { get; init; }
    public int Groups { get; init; } = 1;
}

public readonly record struct ResidualStemLayer(int Kernel, int Channels);

public sealed record ResidualImageGeometry(string Prefix, int Height, int Width, int StemKernel, int StemChannels,
    bool Bottleneck, bool StrideFirst, ResidualImageUnit[] Units, int Classes, int[]? OutputBlocks)
{
    internal static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    public ResidualStemLayer[]? StemLayers { get; init; }
    [JsonIgnore] public int Blocks => checked(Units.Length + (Classes > 0 ? 2 : 1));

    internal static PipelineNetwork Read(JsonElement root)
    {
        var shape = root.GetProperty("residual_image").Deserialize<ResidualImageGeometry>(Options)
            ?? throw new InvalidDataException("Missing residual image layout.");
        shape.Validate();
        int width = shape.Units.Length == 0 ? shape.StemChannels : shape.Units.Max(u => u.Channels);
        return new(PipelineFamily.Residual, Math.Max(0, shape.Blocks - 2), shape.StemChannels, width, 1,
            checked(shape.Height * shape.Width), VisualLayers: shape.Units.Length) { ResidualImage = shape };
    }

    public void Validate()
    {
        if (Prefix == null || Height < 1 || Width < 1 || StemChannels < 1 || StemKernel <= 0 || StemKernel % 2 == 0 ||
            StemLayers != null && (StemLayers.Length == 0 || StemLayers[^1].Channels != StemChannels ||
                StemLayers.Any(s => s.Kernel < 1 || s.Kernel % 2 == 0 || s.Channels < 1)) ||
            Classes < 0 || Units == null || Units.Length == 0 && OutputBlocks is not [0] ||
            Units.Any(unit => string.IsNullOrEmpty(unit.Prefix) || unit.Stride is not (1 or 2) ||
                unit.Inner < 1 || unit.Channels < 1 || unit.Groups <= 0 || unit.Inner % unit.Groups != 0)) throw Invalid();
        if (OutputBlocks is { } levels)
        {
            if (Classes != 0 || levels.Length == 0 || levels[^1] != Units.Length) throw Invalid();
            int previous = -1;
            foreach (int block in levels)
            {
                if (block <= previous) throw Invalid();
                previous = block;
            }
        }
        static InvalidDataException Invalid() => new("Invalid residual image layout.");
    }

    public int BlockOf(string name)
    {
        if (name.EndsWith(".num_batches_tracked", StringComparison.Ordinal)) return PipelineNetwork.Unused;
        if (name.StartsWith(Prefix + "embedder.embedder.", StringComparison.Ordinal)) return 0;
        if (Classes > 0 && name.StartsWith("classifier.1.", StringComparison.Ordinal)) return Blocks - 1;
        for (int i = 0; i < Units.Length; ++i)
            if (name.StartsWith(Units[i].Prefix, StringComparison.Ordinal)) return i + 1;
        return PipelineNetwork.Unused;
    }

    public ImageFeatureShape After(int block)
    {
        if ((uint)block > (uint)Units.Length) throw new ArgumentOutOfRangeException(nameof(block));
        var state = Reduce(new(Height, Width, 3), 4, StemChannels);
        for (int i = 0; i < block; i++) state = Reduce(state, Units[i].Stride, Units[i].Channels);
        return state;
    }

    private static ImageFeatureShape Reduce(ImageFeatureShape input, int stride, int channels) =>
        new((input.Height - 1) / stride + 1, (input.Width - 1) / stride + 1, channels);

    public long TransferBytes(int block)
    {
        if ((uint)block >= (uint)Blocks) throw new ArgumentOutOfRangeException(nameof(block));
        if (block == Blocks - 1) return 0;
        long bytes = checked(37L + After(block).Elements * sizeof(float));
        foreach (int level in OutputBlocks ?? [])
        {
            if (level >= block) break;
            bytes = checked(bytes + 24L + After(level).Elements * sizeof(float));
        }
        return bytes;
    }

    public long[] Workspace(long binaryBytes, int imagePixels = 0, bool features = false)
    {
        if (binaryBytes < 0 || imagePixels < 0) throw new ArgumentOutOfRangeException();
        checked
        {
            var bytes = new long[Blocks];
            long input = (long)Height * Width;
            var stem = Reduce(new(Height, Width, 3), 2, StemChannels);
            var state = After(0);
            long filter = 3L * StemKernel * StemKernel * stem.Rows;
            long initial = Math.Max(stem.Elements + filter, 3 * stem.Elements + state.Elements);
            if (StemLayers != null)
            {
                int previous = 3;
                foreach (var layer in StemLayers)
                {
                    long scratch = (long)previous * layer.Kernel * layer.Kernel;
                    initial = Math.Max(initial, stem.Rows * (scratch + previous + 3L * layer.Channels));
                    previous = layer.Channels;
                }
            }
            bytes[0] = binaryBytes + 8L * Math.Max(input, imagePixels) + (6L * input + initial) * sizeof(float);
            int[] outputs = OutputBlocks ?? [];
            int next = 0;
            long retained = 0;
            for (int i = 0; i < Units.Length; i++)
            {
                var unit = Units[i];
                if (next < outputs.Length && outputs[next] == i)
                {
                    retained += state.Elements;
                    next++;
                }
                var output = Reduce(state, unit.Stride, unit.Channels);
                bool bottleneck = unit.Bottleneck ?? Bottleneck;
                long inner = (long)(bottleneck && !StrideFirst ? state.Rows : output.Rows) * unit.Inner;
                // Include an unpacked 3x3 convolution for CPU kernels without direct convolution.
                long scratch = 9L * output.Rows * (bottleneck ? unit.Inner : Math.Max(state.Channels, unit.Inner));
                bytes[i + 1] = (retained + state.Elements + 4 * output.Elements + 5 * inner + scratch) * sizeof(float);
                state = output;
            }
            long terminal = Classes > 0 && !features ? (2L * state.Elements + 4L * Classes) * sizeof(float) :
                OutputBlocks != null ? 64L * (retained + state.Elements) :
                FeatureMatrixFile.Workspace(state.Elements, state.Channels, 2);
            bytes[^1] = Math.Max(bytes[^1], terminal);
            return bytes;
        }
    }
}
