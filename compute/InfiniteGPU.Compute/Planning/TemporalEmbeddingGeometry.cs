using System.Text.Json;

namespace InfiniteGPU.Compute.Planning;

/// <summary>One input filter bank, time-delay blocks, a statistical reduction and one or more projections.</summary>
public sealed record TemporalEmbeddingGeometry(string Prefix, string Head, int Layers, int Embeddings,
    int Features, int Channels, int PeakChannels, int Output, int SampleRate, int Hop, int Fourier, int MinimumFrames,
    bool Residual, bool Moments, int Attention)
{
    public const string Implementation = "temporal_embedding";
    public const string Spectrum = "preprocessor.featurizer._mel_spec_extractor.";
    public int Pool => Layers + 1;
    public int FirstEmbedding => Pool + (Attention == 0 ? 0 : 1);
    public int End => checked(FirstEmbedding + Embeddings);

    internal static PipelineNetwork Read(JsonElement config)
    {
        var shape = config.GetProperty(Implementation).Deserialize<TemporalEmbeddingGeometry>(Options)
            ?? throw new InvalidDataException("Missing temporal embedding geometry.");
        return new(PipelineFamily.AudioFeatures, shape.End - 2, shape.PeakChannels, shape.PeakChannels,
            1, int.MaxValue, Hop: shape.Hop, SampleRate: shape.SampleRate)
        {
            TemporalEmbedding = shape,
            TemporalFilter = config.TryGetProperty("filter", out var filter) ? filter.Deserialize<TemporalFilter>(Options) : null
        };
    }

    internal static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal long[] Workspace(int sequence, long binaryBytes)
    {
        checked
        {
            long frames = Math.Max(sequence, MinimumFrames);
            var cost = new long[End];
            long segment = (frames * Hop + Fourier) * sizeof(float);
            long spectra = frames * (4L * (Fourier / 2 + 1) + 5L * Features) * sizeof(float);
            cost[0] = binaryBytes + 4 * segment + spectra;
            long rows = frames * PeakChannels * sizeof(float);
            // The aggregate retains successive residual outputs as channel slices across stage boundaries.
            Array.Fill(cost, rows * (Residual ? 8 : 5), 1, Layers);
            Array.Fill(cost, 12L * PeakChannels * sizeof(float), FirstEmbedding, Embeddings);
            cost[Pool] = Math.Max(cost[Pool], (Attention == 0 ? 4L : 9L) * rows + 4L * frames * Attention * sizeof(float));
            return cost;
        }
    }
}

public sealed partial record PipelineNetwork
{
    public TemporalEmbeddingGeometry? TemporalEmbedding { get; init; }
    internal TemporalFilter? TemporalFilter { get; init; }

    private static int TemporalBlock(string name, TemporalEmbeddingGeometry shape)
    {
        if (name.EndsWith(".num_batches_tracked", StringComparison.Ordinal)) return Unused;
        if (name.StartsWith(shape.Prefix + TemporalEmbeddingGeometry.Spectrum, StringComparison.Ordinal)) return 0;
        if (name.StartsWith(shape.Head, StringComparison.Ordinal))
        {
            if (Layer(name, "emb_layers.") is int projection)
                return projection < shape.Embeddings ? checked(shape.FirstEmbedding + projection) : Unused;
            if (shape.Attention > 0 && name.StartsWith(shape.Head + "_pooling.attention_layer.", StringComparison.Ordinal))
                return shape.Pool;
        }
        if (!name.StartsWith(shape.Prefix, StringComparison.Ordinal)) return Unused;
        if (shape.Residual)
        {
            if (name.StartsWith(shape.Prefix + "encoder.feature_agg.", StringComparison.Ordinal)) return shape.Layers;
            if (Layer(name, "encoder.layers.") is int i && i < shape.Layers - 1) return checked(1 + i);
        }
        else if (Layer(name, "encoder.blocks.") is int block && block / 3 < shape.Layers)
            return 1 + block / 3;
        return Unused;
    }
}

/// <summary>Filter parameters and exact channel widths at each transferable boundary.</summary>
public sealed record TemporalFilter(int[] Filters, int[] Dilations, float Preemphasis, float Guard,
    bool Clamp, bool Logarithmic, bool Standardize)
{
    public int[] ProjectionWidths { get; init; } = [];

    public int WidthAfter(TemporalEmbeddingGeometry shape, int block)
    {
        if (block == 0) return shape.Features;
        if (block >= shape.FirstEmbedding) return ProjectionWidths[block - shape.FirstEmbedding];
        if (block == shape.Pool) return checked(2 * shape.Channels);
        int previous = block - 1;
        int width = Filters[previous];
        return shape.Residual && previous > 1 && previous < shape.Layers - 1 ? checked(width * previous) : width;
    }
}
