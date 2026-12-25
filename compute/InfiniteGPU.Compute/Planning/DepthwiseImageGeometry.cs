using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    public DepthwiseImageGeometry? DepthwiseImage { get; init; }
}

/// <summary>One downsampling convolution or one depthwise residual unit.</summary>
public sealed record DepthwiseImageLayer(string Prefix, int Channels, int Kernel, int Expansion, bool ResponseNorm)
{
    [JsonIgnore] public bool Reduction => Expansion == 0;
}

public readonly record struct ImageFeatureShape(int Height, int Width, int Channels)
{
    public int Rows => checked(Height * Width);
    public long Elements => checked((long)Rows * Channels);
    public ImageFeatureShape Reduce(int stride, int channels) => new(Height / stride, Width / stride, channels);
}

/// <summary>Spatial dimensions and all stage boundaries follow the patch and convolution weights.</summary>
public sealed record DepthwiseImageGeometry(string Prefix, int Height, int Width, int Patch, int StemChannels,
    DepthwiseImageLayer[] Layers, int Classes, bool Integrated = false, string? PooledNorm = null,
    int[]? OutputBlocks = null, string[]? OutputNorms = null)
{
    public const string Implementation = "convnext";
    internal static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    [JsonIgnore] public int Blocks => checked(Layers.Length + (Classes > 0 || PooledNorm != null ? 2 : 1));
    [JsonIgnore] public DepthwiseKernels Kernels => new(Integrated);

    internal static PipelineNetwork Read(JsonElement root)
    {
        var shape = root.GetProperty("depthwise_image").Deserialize<DepthwiseImageGeometry>(Options)
            ?? throw new InvalidDataException("Missing depthwise image geometry.");
        shape.Validate();
        int expansion = shape.Layers.Length == 0 ? shape.StemChannels : shape.Layers.Max(l => l.Expansion);
        return new(PipelineFamily.Residual, Math.Max(0, shape.Blocks - 2), shape.StemChannels, expansion,
            1, checked(shape.Height * shape.Width), VisualLayers: shape.Layers.Length) { DepthwiseImage = shape };
    }

    public void Validate()
    {
        if (Prefix == null || Height < 1 || Width < 1 || Patch < 1 || StemChannels < 1 || Classes < 0 ||
            PooledNorm is "" || OutputBlocks != null && (PooledNorm != null || Classes != 0) ||
            Layers == null || (Layers.Length == 0 ? OutputBlocks is not [0] : Layers.All(l => l.Reduction)))
            throw Invalid();
        var shape = After(0);
        foreach (var layer in Layers)
        {
            if (string.IsNullOrEmpty(layer.Prefix) || layer.Kernel <= 0 || layer.Channels < 1 ||
                layer.Expansion < 0 || !layer.Reduction && (layer.Kernel % 2 == 0 || layer.Channels != shape.Channels))
                throw Invalid();
            if (layer.Reduction) shape = shape.Reduce(layer.Kernel, layer.Channels);
        }
        if (shape.Rows <= 0) throw Invalid();
        if (OutputNorms != null && (OutputNorms.Length != OutputBlocks?.Length || OutputNorms.Any(string.IsNullOrEmpty)))
            throw Invalid();
        if (OutputBlocks is { } outputs)
        {
            if (outputs.Length == 0 || outputs[^1] != Layers.Length || !Integrated && outputs[0] < 0) throw Invalid();
            int previous = -2;
            foreach (int block in outputs)
            {
                if (block <= previous || block > Layers.Length) throw Invalid();
                previous = block;
            }
        }
        static InvalidDataException Invalid() => new("Invalid depthwise convolution stack.");
    }

    public int BlockOf(string name)
    {
        if (name.StartsWith(Prefix + Kernels.Stem + ".", StringComparison.Ordinal) ||
            name.StartsWith(Prefix + Kernels.StemNorm + ".", StringComparison.Ordinal)) return 0;
        if (PooledNorm != null && name.StartsWith(PooledNorm + ".", StringComparison.Ordinal)) return Blocks - 1;
        // A feature is captured just before its successor mutates it. No copy crosses
        // a cut on that boundary. The last feature is normalized in the terminal block.
        if (OutputNorms != null)
            for (int i = 0; i < OutputNorms.Length; ++i)
                if (name.StartsWith(OutputNorms[i] + ".", StringComparison.Ordinal))
                    return Math.Min(OutputBlocks![i] + 1, Blocks - 1);
        for (int i = 0; i < Layers.Length; i++)
            if (name.StartsWith(Layers[i].Prefix, StringComparison.Ordinal)) return i + 1;
        if (Classes > 0 && (name.StartsWith(Prefix + "layernorm.", StringComparison.Ordinal) ||
            name.StartsWith("classifier.", StringComparison.Ordinal))) return Blocks - 1;
        return PipelineNetwork.Unused;
    }

    public ImageFeatureShape After(int block)
    {
        if (block == -1) return new(Height, Width, 3);
        if ((uint)block > (uint)Layers.Length) throw new ArgumentOutOfRangeException(nameof(block));
        var state = new ImageFeatureShape(Height / Patch, Width / Patch, StemChannels);
        for (int i = 0; i < block; i++)
            if (Layers[i].Reduction) state = state.Reduce(Layers[i].Kernel, Layers[i].Channels);
        return state;
    }

    public long TransferBytes(int block)
    {
        if ((uint)block >= (uint)Blocks) throw new ArgumentOutOfRangeException(nameof(block));
        if (block == Blocks - 1) return 0;
        long bytes = checked(37L + After(block).Elements * sizeof(float));
        foreach (int level in OutputBlocks ?? [])
        {
            if (level >= block) break;
            bytes = checked(bytes + 24 + After(level).Elements * sizeof(float));
        }
        return bytes;
    }

    public long[] Workspace(long binaryBytes, int imagePixels = 0, int tile = int.MaxValue, bool features = false)
    {
        if (binaryBytes < 0 || imagePixels < 0 || tile < 1) throw new ArgumentOutOfRangeException();
        checked
        {
            var bytes = new long[Blocks];
            long input = (long)Width * Height;
            var state = After(0);
            bytes[0] = binaryBytes + 8L * Math.Max(input, imagePixels) +
                (6L * input + 3L * state.Elements) * sizeof(float);
            int[] outputs = OutputBlocks ?? [];
            long retained = outputs is [-1, ..] ? input * 3 : 0;
            bytes[0] += retained * sizeof(float);
            int next = retained > 0 ? 1 : 0;
            for (int i = 0; i < Layers.Length; ++i)
            {
                var layer = Layers[i];
                if (next < outputs.Length && outputs[next] == i)
                {
                    retained += state.Elements;
                    next++;
                }
                if (layer.Reduction)
                {
                    long previous = state.Elements;
                    state = state.Reduce(layer.Kernel, layer.Channels);
                    bytes[i + 1] = (retained + 3L * previous + 2L * state.Elements) * sizeof(float);
                    continue;
                }
                // Independent pointwise rows reuse the same tile. Global response normalization
                // retains one scalar per expanded channel between the two row passes.
                long rows = Math.Min(tile, state.Rows);
                long projection = rows * (3L * layer.Expansion + 2L * layer.Channels) + 8L * layer.Expansion;
                long convolution = (long)layer.Kernel * layer.Kernel * state.Rows;
                bytes[i + 1] = (retained + 4L * state.Elements + Math.Max(convolution, projection)) * sizeof(float);
            }
            long terminal = Classes > 0 && !features ? (3L * state.Elements + 4L * Classes) * sizeof(float) :
                OutputBlocks != null ? 64L * (retained + state.Elements) :
                FeatureMatrixFile.Workspace(state.Elements + (PooledNorm == null ? 0 : state.Channels), state.Channels, 4);
            bytes[^1] = Math.Max(bytes[^1], terminal);
            return bytes;
        }
    }
}
