using System.Globalization;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record Workload
{
    /// <summary>Always-used matrices that fit in addition to the streamed assignment.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectionRetention? ResidentProjections { get; init; }
}

internal readonly record struct ProjectionGroup(long Elements, long EncodedBytes)
{
    public static ProjectionGroup operator +(ProjectionGroup left, ProjectionGroup right) =>
        new(checked(left.Elements + right.Elements), checked(left.EncodedBytes + right.EncodedBytes));
}

/// <summary>One flag per layer. Keep neither (0), attention (a), feed-forward (f) or both (1)
/// including routing and shared projections. Routed experts always read only their own rows.</summary>
public sealed record ProjectionRetention(string Layers, bool Head)
{
    internal const char Attention = 'a';
    internal const char FeedForward = 'f';

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExpertReaders { get; init; }

    internal static bool Supports(TransformerShape model) => model.Gated == null && model.Hybrid == null &&
        (model.Storage != null || model.Delta == null && model.Experts == null);

    internal void Validate(TransformerShape model, bool streaming)
    {
        if (!streaming || !Supports(model) || ExpertReaders && model.Experts is not { Stacked: false } ||
            Layers == null || Layers.Length != model.Layers ||
            Layers.AsSpan().ContainsAnyExcept("01af"))
            throw new InvalidDataException("Invalid projection retention schedule.");
    }

    internal static char Component(ReadOnlySpan<char> suffix) =>
        suffix.Contains(".mlp.", StringComparison.Ordinal) || suffix.Contains(".block_sparse_moe.", StringComparison.Ordinal) ||
          suffix.Contains(".fc1.", StringComparison.Ordinal) || suffix.Contains(".fc2.", StringComparison.Ordinal) ||
          suffix.Contains(".DenseReluDense.", StringComparison.Ordinal)
            ? FeedForward : Attention;

    internal static ProjectionGroup Projections(TransformerShape model, int layer, char part, int sourceBytes)
    {
        checked
        {
            if (model.Storage is { } storage) return storage.Projections(model, layer, part);
            long width = model.Width;
            long attention = 2L * width * (model.QueryWidth + (long)model.KeyValueWidth);
            long feedForward = (model.Absolute == null ? 3L : 2L) * width * model.Expansion;
            long elements = layer < 0 ? model.EmbeddingElements : part switch
            {
                Attention => attention,
                FeedForward => feedForward,
                _ => attention + feedForward
            };
            return new(elements, elements * sourceBytes);
        }
    }

    internal static long LayerBytes(TransformerShape model, int layer, int elementBytes, char part = '1') =>
        checked(Projections(model, layer, part, elementBytes).Elements * elementBytes);

    internal long Bytes(TransformerShape model, LayerRange layers, bool projects, int elementBytes)
    {
        int vocabulary = layers.Slice is { TokenCount: > 0 } partial ? partial.TokenCount : model.Vocabulary;
        long bytes = projects && Head ? checked((long)vocabulary * model.Width * elementBytes) : 0;
        for (int i = layers.Start; i < layers.End; ++i)
            if (Layers[i] != '0') bytes = checked(bytes + LayerBytes(model, i, elementBytes, Layers[i]));
        return ExpertReaders ? checked(bytes + ReaderBytes(model, layers)) : bytes;
    }

    public static int ReaderSlots(TransformerShape model, LayerRange layers)
    {
        if (model.Experts is not { Stacked: false } experts) return 0;
        int routed = experts.Pattern.AsSpan(layers.Start, layers.Count).Count('e');
        return checked(3 * routed * experts.Selected);
    }

    internal static long ReaderBytes(TransformerShape model, LayerRange layers)
    {
        int slots = ReaderSlots(model, layers);
        if (slots == 0) return 0;
        // Three readers per selected expert, no tensor data. Include dictionary
        // slots, route IDs and file handles. Grouped codes may own three extra
        // streams for the scales, zeros and channel-to-group mapping.
        long perReader = model.Storage?.Packing == null ? 768 : 2048;
        return checked(512L + slots * perReader);
    }

    public bool Includes(string name, string layerRoot, string head)
    {
        if (name == head) return Head;
        if (!name.StartsWith(layerRoot, StringComparison.Ordinal)) return false;
        var suffix = name.AsSpan(layerRoot.Length);
        int end = suffix.IndexOf('.');
        if (end < 1 || !int.TryParse(suffix[..end], NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
            (uint)index >= (uint)Layers.Length)
            throw new InvalidDataException("Invalid decoder layer index.");
        return (Layers[index] == '1' || Layers[index] == Component(suffix)) &&
            !suffix.Contains(".experts.", StringComparison.Ordinal);
    }
}
