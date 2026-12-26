using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Learned positions, affine normalization, packed attention and two feed-forward matrices.</summary>
public sealed record AbsoluteProjection(string Prefix, string Activation, bool ScaleAttention = true, bool ScaleByLayer = false)
{
    public string Tokens => Prefix + "wte.weight";
    public string Positions => Prefix + "wpe.weight";
    public string Norm => Prefix + "ln_f.";
    public string Layer(int index) => FormattableString.Invariant($"{Prefix}h.{index}.");
}

/// <summary>Dense decoder geometry. All byte counts describe the selected runtime representation, not the download.</summary>
public sealed record TransformerShape(
    int Layers, int Width, int Expansion, int Heads, int KeyValueHeads, int HeadWidth, int Vocabulary,
    int Context, bool Tied, bool AttentionBias, double Theta, double Epsilon,
    bool QueryKeyNorm = false, int SlidingWindow = 0, string? WindowPattern = null,
    RotaryScaling? Scaling = null, bool OutputBias = false, bool FeedForwardBias = false, int FirstWindowLayer = 0,
    AbsoluteProjection? Absolute = null)
{
    public int? PartialRotation { get; init; }
    public int RotaryChannels => Latent?.Rotary ?? Delta?.RotaryChannels ?? PartialRotation ?? HeadWidth;
    public int QueryWidth => checked(Heads * HeadWidth);
    public int ProjectedQueryWidth => checked(QueryWidth * (Delta == null ? 1 : 2));
    public long LookupBytes => Latent is { Index: { } index } latent && latent.Pattern.Contains('s')
        ? (long)Math.Min(index.Budget, Context) * sizeof(int) : Delta?.Streams?.Lexical is { } rows
        ? checked((long)rows.Heads * rows.Layers.Length * sizeof(int)) : 0;
    public int StateWidth => checked(Width * (Delta?.Streams?.Count ?? 1));
    public DecoderStorage? Storage { get; init; }
    public ExpertGeometry? Experts { get; init; }
    public LatentAttentionGeometry? Latent { get; init; }
    // Older clients do not apply the separate query scale of latent YaRN
    // attention. This also matters for ordinary whole-layer assignments.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool RequiresTensorProtocol => Latent != null && Scaling?.Kind == "yarn";
    public ResidualNormalization? Residuals { get; init; }
    public DecoderTower? Tower { get; init; }
    internal long SharedWeightBytes => CrossAttention?.Relative is { } relative
        ? checked(relative.SharedElements(Heads) * relative.BiasBytes)
        : Scaling is { Stored: true } ? (long)RotaryChannels * sizeof(float) : 0;
    public RotaryAxes? Axes { get; init; }
    public string LayerRoot => CrossAttention?.Root ?? StateSpace?.Root ?? Delta?.Prefix ?? Tower?.Root ?? "model.";
    public string LayerPrefix => Absolute is { } absolute ? absolute.Prefix + "h." : CrossAttention?.LayerRoot ?? LayerRoot + "layers.";
    public string HeadName => CrossAttention?.Head ?? Tower?.Head ?? WeightLayout.Output;
    public CrossAttentionGeometry? CrossAttention { get; init; }
    // Absolute position embeddings are row-addressable. Relative head biases and
    // the final vocabulary bias are consumed as whole tensors.
    public bool IsStaticTable(string name) =>
        StateSpace != null && name.EndsWith(".mixer.A_log", StringComparison.Ordinal) ||
        CrossAttention != null && (name == "final_logits_bias" ||
            CrossAttention.Relative != null && name.EndsWith(RelativeDecoderProjection.Table, StringComparison.Ordinal));
    public DeltaGeometry? Delta { get; init; }
    public SelectiveStateGeometry? StateSpace { get; init; }
    public GatedStorage? Gated { get; init; }
    public HybridTextGeometry? Hybrid { get; init; }
    // The residual stays full-width even when a subset of depthwise filters runs here.
    private int? _convolutionWidth;
    [System.Text.Json.Serialization.JsonIgnore]
    public int ConvolutionWidth { get => _convolutionWidth ?? Width; internal init => _convolutionWidth = value; }
    public int KeyValueWidth => checked(KeyValueHeads * HeadWidth);
    public long EmbeddingElements => (long)Vocabulary * Width;
    public long PositionElements => CrossAttention?.Relative != null ? 0 : CrossAttention is { } cross
        ? checked(((cross.Sinusoidal ? 0L : (long)Context + cross.PositionOffset) + (cross.EmbeddingNorm ? 2 : 0)) * Width)
        : Absolute == null ? 0 : checked((long)Context * Width);
    internal bool LearnedPositions => Absolute != null || CrossAttention is { Relative: null, Sinusoidal: false };
    internal bool IsPositionTable(string name) =>
        Absolute != null ? name == Absolute.Positions : CrossAttention is { Relative: null, Sinusoidal: false } cross &&
            name == cross.Root + "embed_positions.weight";
    internal long ResidentPositions(bool stream) => !stream ? PositionElements :
        CrossAttention?.EmbeddingNorm == true ? 2L * Width : 0;
    public long FinalElements => Delta?.Streams is { } streams ? streams.FinalElements(Width) :
        CrossAttention?.Relative != null ? Width : CrossAttention is { } cross
        ? (cross.FinalNorm ? 2L * Width : 0)
        : Absolute == null ? Width : 2L * Width;
    public long BlockElements => StateSpace != null ? StateSpace.BlockElements(Width, Expansion) :
        CrossAttention?.Relative is { } relative ? relative.BlockElements(this) :
        CrossAttention is { } cross ? cross.BlockElements(Width, Expansion) : Absolute != null
        ? checked(4L * Width * QueryWidth + 2L * Width * Expansion + 3L * QueryWidth +
            (OutputBias ? 6L : 4L) * Width + Expansion)
        : checked(2L * Width * (QueryWidth + KeyValueWidth)
        + 3L * Width * Expansion + (Residuals == null ? 2L : 4L) * Width + (Gated != null ? (long)Width * QueryWidth + 2L * Width : 0)
        + (AttentionBias ? QueryWidth + 2L * KeyValueWidth : 0)
        + (QueryKeyNorm ? 2L * HeadWidth : 0) + (OutputBias ? Width : 0) + (FeedForwardBias ? 2L * Expansion + Width : 0));
    // Logical operations are independent of how each projection is encoded on disk.
    internal long LayerElements(LayerRange range) => Storage?.LayerElements(this, range)
        ?? Hybrid?.Layout.LayerElements(range) ?? checked(BlockElements * range.Count);

    public int WindowFor(int layer) => Hybrid?.Geometry.WindowFor(layer) ??
        ((WindowPattern == null ? layer >= FirstWindowLayer : WindowPattern[layer] == 's') ? SlidingWindow : 0);
    public void Validate()
    {
        Scaling?.Validate();
        Residuals?.Validate(this);
        Tower?.Validate(this);
        Gated?.Validate(Layers);
        Delta?.Validate(this);
        Latent?.Validate(this);
        StateSpace?.Validate(this);
        if (PartialRotation != null && (Absolute != null || Delta != null || Hybrid != null || Gated != null ||
            PartialRotation is <= 0 || PartialRotation > HeadWidth || PartialRotation % 2 != 0 ||
            Storage is { AdjacentRotary: true }) ||
            Scaling is { Adaptive: true } scale && (scale.OriginalContext > Context ||
                scale.Factors is { } bands && bands.Short.Length != RotaryChannels / 2 ||
                Axes != null || Hybrid != null || Gated != null || Delta != null || Residuals?.LocalScaling != null))
            throw new InvalidDataException("Invalid rotary dimension or frequency count.");
        if (Axes != null && (!Axes.Fits(RotaryChannels) || Absolute != null || Gated != null || Hybrid != null))
            throw new InvalidDataException("Invalid rotary axis configuration.");
        if (Layers < 1 || Width < 2 || Expansion < 1 ||
            StateSpace == null && (Heads < 1 || HeadWidth < 1 || Absolute == null && CrossAttention == null && HeadWidth % 2 != 0 ||
                (long)Heads * HeadWidth > int.MaxValue || KeyValueHeads < 1 || KeyValueHeads > Heads || Heads % KeyValueHeads != 0) ||
            Absolute != null && (Absolute.Prefix == null || Absolute.Prefix.Any(char.IsControl) ||
                Heads != KeyValueHeads || QueryWidth != Width || QueryKeyNorm || SlidingWindow != 0 ||
                WindowPattern != null || Scaling != null || !AttentionBias || !OutputBias || !FeedForwardBias ||
                Absolute.Activation is not ("gelu_new" or "gelu" or "gelu_pytorch_tanh" or "gelu_fast" or "relu" or "silu")) ||
            Vocabulary < 2 || Context < 1 || SlidingWindow < 0 || FirstWindowLayer < 0 ||
            WindowPattern != null && (WindowPattern.Length != Layers || WindowPattern.Any(c => c is not ('s' or 'f'))) ||
            Scaling?.Kind == "yarn" && Theta <= 1 ||
            !double.IsFinite(Theta) || Theta < 1 || !double.IsFinite(Epsilon) || Epsilon is <= 0 or >= 1)
            throw new InvalidDataException("Invalid decoder dimensions, grouped-query heads or normalization settings.");
        Hybrid?.Validate(this);
        CrossAttention?.Validate(this);
        Experts?.Validate(this);
    }
}

public readonly record struct LayerRange(int Start, int Count)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TensorSlice? Slice { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ProjectionRetention? SliceRetention { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TensorSection? Section { get; init; }
    public int End => checked(Start + Count);
    public void Validate(int layers)
    {
        if (Start < 0 || Count < 1 || Count > layers || Start > layers - Count ||
            SliceRetention != null && Slice == null ||
            Section != null && (Count != 1 || Slice != null || Section.First < 0 ||
                Section.Count <= 0 || Section.Total <= 0 || Section.First > Section.Total - Section.Count))
            throw new ArgumentOutOfRangeException(nameof(Count), "Invalid layer interval.");
    }
}

/// <summary>One interval of an encoder block. Attention counts heads, the feed-forward part counts neurons.</summary>
public sealed record TensorSection(bool Attention, int First, int Count, int Total)
{
    [System.Text.Json.Serialization.JsonIgnore] public bool Starts => First == 0;
    [System.Text.Json.Serialization.JsonIgnore] public bool Ends => (long)First + Count == Total;

    // Paired classifiers and divided video attention apply two consecutive
    // projections. Keep them contiguous in the assignment but reduce each separately.
    public bool Second(bool paired) => Attention && paired && First >= Total / 2;

    public TensorSection Operator(bool paired)
    {
        if (!Attention || !paired) return this;
        int heads = Total / 2;
        int first = Second(paired) ? First - heads : First;
        if (Total <= 0 || Total % 2 != 0 || first < 0 || Count < 1 || first > heads - Count)
            throw new InvalidDataException("A tensor section cannot span two attention operations.");
        return new(true, first, Count, heads);
    }
}
