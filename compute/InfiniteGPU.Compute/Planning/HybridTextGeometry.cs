using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Scalar-only lease for a text tower. Storage records one physical encoding per logical tensor.</summary>
public sealed record HybridTextGeometry(HybridGeometry Geometry, string Prefix, string Head, int Vocabulary, string Storage)
{
    public const string Implementation = "hybrid_text";
    public HybridFeedbackGeometry? Feedback { get; init; }
    public PackingTable? Packing { get; init; }
    public int? AudioStartToken { get; init; }
    public int? MixedStartToken { get; init; }

    internal int? Token(JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var item) || item.ValueKind == JsonValueKind.Null) return null;
        if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() > 0) item = item[0];
        if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out int id) || (uint)id >= Vocabulary)
            throw new NotSupportedException(TensorProgram.Incomplete);
        return id;
    }

    private static readonly ConditionalWeakTable<HybridTextGeometry, HybridTextLayout> Layouts = new();
    internal HybridTextLayout Layout => Layouts.GetValue(this, static model => HybridTextLayout.Compile(model));

    internal long SliceBytes(TransformerShape model, Workload job, TensorSlice slice) => Layout.SliceBytes(model, job, slice);

    [JsonIgnore] public string Tokens => Prefix + "embed_tokens.weight";
    [JsonIgnore] public bool Tied => Head == Tokens;
    [JsonIgnore] public bool Quantized => Packing != null || Compressed;
    [JsonIgnore] public bool Compressed => Storage.Any(c => c >= 'A' + (int)ProjectionStorage.MxFp8);

    public long Bytes(TransformerShape model, LayerRange range, bool returnToEmbedding, int residentWidth = 0,
        bool streamWeights = false)
    {
        range.Validate(model.Layers);
        if (returnToEmbedding && !Tied || residentWidth is not (0 or 2 or 4))
            throw new InvalidDataException("Invalid hybrid projection assignment.");
        return Layout.Bytes(range, returnToEmbedding, residentWidth, streamWeights);
    }

    internal void Validate(TransformerShape shape)
    {
        var g = Geometry;
        if (g == null || string.IsNullOrEmpty(g.Operators) || g.Operators.Any(op => op is not ('c' or 'f' or 's')) ||
            g.Axial || g.Layers != shape.Layers || g.Width != shape.Width || g.Expansion != shape.Expansion ||
            g.Heads != shape.Heads || g.KeyValueHeads != shape.KeyValueHeads || g.HeadWidth != shape.HeadWidth ||
            g.Epsilon != shape.Epsilon || g.Positions != shape.Context || g.Theta != shape.Theta ||
            g.Window != shape.SlidingWindow || !shape.QueryKeyNorm || shape.AttentionBias || shape.FeedForwardBias ||
            shape.OutputBias || shape.Absolute != null || shape.Delta != null || shape.Storage != null ||
            shape.Gated != null || shape.Scaling != null || shape.WindowPattern != null ||
            shape.Vocabulary != Vocabulary || shape.Tied != Tied || g.Operators.Contains('c') && g.Kernel < 1 ||
            AudioStartToken is { } audio && (uint)audio >= Vocabulary ||
            MixedStartToken is { } mixed && (uint)mixed >= Vocabulary ||
            g.Operators.Contains('s') && g.Window < 1 || !double.IsFinite(g.SlidingTheta) || g.SlidingTheta < 1 ||
            !double.IsFinite(g.RotaryFraction) || g.RotaryFraction is < 0 or > 1 ||
            !double.IsFinite(g.SlidingFraction) || g.SlidingFraction is < 0 or > 1 ||
            string.IsNullOrEmpty(Storage) || Prefix == null || Prefix.Length > 0 && !Prefix.EndsWith('.') ||
            Prefix.Any(char.IsControl) || string.IsNullOrEmpty(Head) || Head.Any(char.IsControl) ||
            !Tied && !Head.EndsWith("lm_head.weight", StringComparison.Ordinal))
            throw new InvalidDataException("Incompatible hybrid text geometry.");
        Feedback?.Validate(this);
        _ = Layout;
    }
}
