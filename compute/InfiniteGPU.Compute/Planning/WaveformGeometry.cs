using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Convolutional waveform front end and optional Transformer attention and output heads.</summary>
public sealed record WaveformGeometry(string Prefix, bool Stable, bool Weighted, int Buckets, int MaxDistance,
    int Vocabulary, int Projection, int Labels)
{
    internal const string Property = "waveform";
    public const string PositionTable = "encoder.layers.0.attention.rel_attn_embed";
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    [JsonIgnore] internal string? Task { get; init; }
    [JsonIgnore] internal int Receptive { get; init; }
    [JsonIgnore] public bool MissingCtcVocabulary { get; init; }
    public WaveformConformer? Conformer { get; init; }
    internal int InputWidth(int hop) => Conformer is { Channels: > 0 } ? WaveformConformer.Receptive(hop) : Receptive;
    internal bool Ctc => Vocabulary > 0 && Task is null or "automatic-speech-recognition";
    private bool Classify => Labels > 0 && Task is null or "audio-classification";
    // Without a learned output, the last encoder layer can return the requested features directly.
    internal bool Terminal => Stable || Classify || Ctc;

    internal JsonNode? Write() => JsonSerializer.SerializeToNode(this, Options);
    internal static WaveformGeometry? Read(JsonElement config)
    {
        if (!config.TryGetProperty(Property, out var item)) return null;
        var shape = item.Deserialize<WaveformGeometry>(Options);
        if (shape is null || shape.Conformer is { Channels: > 0 }) return shape;
        var (_, receptive) = SpeechWindow.Convolutions(config.GetProperty("conv_stride").Deserialize<int[]>(),
            config.GetProperty("conv_kernel").Deserialize<int[]>());
        return shape with { Receptive = receptive };
    }

    internal int? OutputBlock(string name, int last)
    {
        if (name == "layer_weights") return Classify && Weighted ? PipelineNetwork.Shared : PipelineNetwork.Unused;
        if (name.StartsWith("classifier.", StringComparison.Ordinal) || name.StartsWith("projector.", StringComparison.Ordinal))
            return Classify ? last : PipelineNetwork.Unused;
        if (name.StartsWith("lm_head.", StringComparison.Ordinal)) return Ctc ? last : PipelineNetwork.Unused;
        if (!name.StartsWith(Prefix, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        var suffix = name.AsSpan(Prefix.Length);
        if (suffix.EndsWith(".num_batches_tracked", StringComparison.Ordinal) ||
            Conformer != null && suffix.StartsWith("encoder.pos_conv_embed.", StringComparison.Ordinal))
            return PipelineNetwork.Unused;
        if (suffix.SequenceEqual(PositionTable + ".weight")) return PipelineNetwork.Shared;
        if (suffix.StartsWith("encoder.layers.", StringComparison.Ordinal)) return null;
        if (suffix.StartsWith("encoder.layer_norm.", StringComparison.Ordinal)) return Stable ? last : 0;
        if (suffix.StartsWith("feature_extractor.", StringComparison.Ordinal) ||
            suffix.StartsWith("feature_projection.", StringComparison.Ordinal) ||
            suffix.StartsWith("encoder.pos_conv_embed.", StringComparison.Ordinal)) return 0;
        return PipelineNetwork.Unused;
    }

    public static int QueryRows(int positions, int heads) =>
        Math.Clamp(PipelinePlanner.MaximumPrefixMaskBytes / sizeof(float) / heads / positions, 1, positions);

    internal long[] Workspace(PipelineNetwork model, int frames, long binaryBytes)
    {
        checked
        {
            long rows = (long)frames * model.Width;
            long mix = Classify && Weighted ? 2 * rows : 0;
            long gate = Buckets > 0 ? 20L * frames * model.Heads : 0;
            long scores = (long)QueryRows(frames, model.Heads) * frames * model.Heads;
            long encoder = 10 * rows + mix + gate + 2L * frames * model.Expansion + (Buckets > 0 ? 3 : 2) * scores;
            long outputs = Math.Max(Ctc ? CtcScores.Workspace(Vocabulary, frames) : 0,
                Classify ? (frames + 4L) * Projection + 8L * Labels : 0);
            long head = 5 * rows + mix + outputs;
            long stem = 4L * frames * model.WaveformChannelsPerStep + 10 * rows + mix;
            if (Conformer != null)
            {
                encoder = Conformer.LayerWorkspace(model, frames, scores) + mix;
                if (Conformer.Channels > 0) stem += Conformer.StemWorkspace(model.Hop, frames);
            }
            var costs = new long[model.Blocks];
            Array.Fill(costs, encoder * sizeof(float) + binaryBytes);
            costs[0] = stem * sizeof(float) + binaryBytes;
            costs[^1] = Math.Max(head, Terminal ? 0 : encoder) * sizeof(float) + binaryBytes;
            return costs;
        }
    }
}
