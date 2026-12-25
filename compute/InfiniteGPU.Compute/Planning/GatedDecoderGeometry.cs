using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

public sealed record RotaryParameters(double RopeTheta, string RopeType);

/// <summary>Grouped attention with an output gate, centered pre/post RMS norms and optional per-layer RoPE.</summary>
public sealed record GatedTextGeometry(int NumHiddenLayers, int HiddenSize, int IntermediateSize, int NumAttentionHeads,
    int NumKeyValueHeads, int HeadDim, int VocabSize, int MaxPositionEmbeddings, int SlidingWindow, string[] LayerTypes,
    double[] LayerRopeTheta, double RmsNormEps, double PostNormEps, double QkScaleFactor, double OutputMultiplier,
    double FinalLogitSoftcapping, string HiddenActivation, bool TieWordEmbeddings, bool AttentionBias,
    int? BosTokenId, JsonElement? EosTokenId)
{
    [JsonIgnore] public TransformerShape Shape => new(NumHiddenLayers, HiddenSize, IntermediateSize, NumAttentionHeads,
        NumKeyValueHeads, HeadDim, VocabSize, MaxPositionEmbeddings, TieWordEmbeddings, AttentionBias,
        LayerRopeTheta.FirstOrDefault(x => x > 0, 1), RmsNormEps, SlidingWindow: SlidingWindow,
        WindowPattern: new string(LayerTypes.Select(t => t == "full_attention" ? 'f' : 's').ToArray()));

    public void Validate()
    {
        if (LayerTypes == null || LayerTypes.Length != NumHiddenLayers ||
            LayerTypes.Any(t => t is not ("full_attention" or "sliding_attention")) ||
            LayerTypes.Contains("sliding_attention") && SlidingWindow <= 0 ||
            LayerRopeTheta == null || LayerRopeTheta.Length != NumHiddenLayers ||
            LayerRopeTheta.Any(d => !double.IsFinite(d) || d != 0 && d < 1) ||
            !double.IsFinite(PostNormEps) || PostNormEps is <= 0 or >= 1 ||
            !double.IsFinite(QkScaleFactor) || QkScaleFactor <= 0 ||
            !double.IsFinite(OutputMultiplier) || OutputMultiplier <= 0 ||
            !double.IsFinite(FinalLogitSoftcapping) || FinalLogitSoftcapping <= 0 ||
            BosTokenId is { } bos && (uint)bos >= (uint)VocabSize ||
            HiddenActivation != "silu" || TieWordEmbeddings || AttentionBias)
            throw new NotSupportedException("Unsupported gated decoder operations.");
        Shape.Validate();
    }
}

/// <summary>Two-dimensional rotary attention over a temporal patch projection, followed by space-to-depth.</summary>
public sealed partial record AxialTowerGeometry(int NumHiddenLayers, int HiddenSize, int IntermediateSize, int NumAttentionHeads,
    int PatchSize, int PatchTemporal, int PosEmbHeight, int PosEmbWidth, int MergeSize, string HiddenAct,
    double LayerNormEps, RotaryParameters RopeParameters, string[] LayerTypes)
{
    [JsonIgnore] public int Patches => checked(PosEmbHeight * PosEmbWidth);
    [JsonIgnore] public int Tokens => checked(Patches / MergeSize / MergeSize);
    [JsonIgnore] public int Channels => checked(PatchTemporal * 3 * PatchSize * PatchSize);

    internal void Validate()
    {
        if (NumHiddenLayers <= 0 || HiddenSize <= 0 || IntermediateSize <= 0 || NumAttentionHeads <= 0 ||
            HiddenSize % NumAttentionHeads != 0 || HiddenSize / NumAttentionHeads % 4 != 0 ||
            PatchSize <= 0 || PatchTemporal <= 0 || PosEmbHeight <= 0 || PosEmbHeight != PosEmbWidth ||
            MergeSize <= 0 || PosEmbHeight % MergeSize != 0 || HiddenAct != "gelu" ||
            !double.IsFinite(LayerNormEps) || LayerNormEps is <= 0 or >= 1 ||
            RopeParameters is not { RopeType: "default" or "axial", RopeTheta: >= 1 } ||
            !double.IsFinite(RopeParameters.RopeTheta) || LayerTypes == null || LayerTypes.Length != NumHiddenLayers ||
            LayerTypes.Any(t => t is not ("full_attention" or "window_attention")))
            throw new NotSupportedException("Unsupported axial tower operations.");
    }
}

public sealed partial record GatedDecoderGeometry(GatedTextGeometry TextConfig, AxialTowerGeometry? VisionConfig = null,
    int ImageTokenId = -1, int VideoTokenId = -1, int OutHiddenSize = 0, int ProjectorHiddenSize = 0,
    string? ProjectorHiddenAct = null)
{
    public const string Implementation = "gated_decoder";
    public const string Language = "model.language_model.";
    public const string Vision = "model.vision_tower.";
    [JsonIgnore] public int Embedding => VisionConfig is { } v ? checked(v.NumHiddenLayers + 2) : 0;
    [JsonIgnore] public int Projection => checked(Embedding + TextConfig.NumHiddenLayers + 1);

    internal static GatedDecoderGeometry Read(JsonElement config)
    {
        var shape = config.Deserialize<GatedDecoderGeometry>(WindowGeometry.Options)
            ?? throw new InvalidDataException("Missing gated decoder layout.");
        shape.Validate();
        return shape;
    }

    public void Validate()
    {
        if (TextConfig == null) throw new InvalidDataException("Missing gated decoder dimensions.");
        TextConfig.Validate();
        if (VisionConfig is not { } v) return;
        v.Validate();
        if ((uint)ImageTokenId >= (uint)TextConfig.VocabSize ||
            OutHiddenSize != checked(v.HiddenSize * v.MergeSize * v.MergeSize) ||
            ProjectorHiddenSize <= 0 || ProjectorHiddenAct != "gelu")
            throw new NotSupportedException("Invalid patch projector.");
    }

    public GatedDecoderGeometry ForTask(string task) =>
        task == "text-generation" && VisionConfig != null ? this with { VisionConfig = null } : this;

    internal PipelineNetwork Network() => new(PipelineFamily.Causal, Projection - 1, TextConfig.HiddenSize,
        TextConfig.IntermediateSize, TextConfig.NumAttentionHeads, TextConfig.MaxPositionEmbeddings,
        VisualLayers: VisionConfig?.NumHiddenLayers ?? 0) { Gated = this };

    public long[] Workspace(int sequence, long binaryBytes, int tile = int.MaxValue, int inputGridRows = 0,
        int videoFrames = 0, int sourcePixels = 0)
    {
        checked
        {
            var bytes = new long[Projection + 1];
            // Input bytes, widened FP32 tile and a transient projection can coexist.
            long widest = Math.Max(Math.Max(TextConfig.Shape.QueryWidth, TextConfig.HiddenSize), TextConfig.IntermediateSize);
            if (VisionConfig is { } tower)
                widest = Math.Max(widest, Math.Max(Math.Max(tower.HiddenSize, tower.IntermediateSize), tower.Channels));
            long tiles = 3L * Math.Max(PipelinePlanner.ConversionBufferBytes, widest * sizeof(float));
            long count = sequence;
            if (VisionConfig is { } v)
            {
                int n = inputGridRows == 0 ? v.Patches : inputGridRows;
                long output = v.OutputRows(inputGridRows);
                for (int i = 0; i < v.NumHiddenLayers; i++)
                    bytes[1 + i] = tiles + v.LayerWorkspace(n, tile, v.LayerTypes[i] == "window_attention");
                bytes[0] = binaryBytes + tiles + (videoFrames == 0 ? 4L * sourcePixels : 0) +
                    sizeof(float) * (long)n * (2L * v.Channels + 4L * v.HiddenSize);
                bytes[Embedding - 1] = tiles + sizeof(float) *
                    (output * (4L * OutHiddenSize + 2L * TextConfig.HiddenSize) +
                        Math.Min(output, tile) * (3L * ProjectorHiddenSize + TextConfig.HiddenSize));
                count += videoFrames > 0 ? VideoTokens(videoFrames, inputGridRows) : output + 2L;
            }

            var text = TextConfig;
            long tokens = Math.Min(count, text.MaxPositionEmbeddings);
            long vectors = tokens * (8L * text.HiddenSize + 4L * text.IntermediateSize + 4L * text.Shape.QueryWidth);
            bytes[Embedding] = tiles + sizeof(float) * 5L * tokens * text.HiddenSize;
            for (int i = 0; i < text.NumHiddenLayers; i++)
            {
                long context = text.LayerTypes[i] == "full_attention" ? tokens : Math.Min(tokens, text.SlidingWindow);
                bytes[Embedding + i + 1] = tiles + sizeof(float) * (vectors +
                    2L * tokens * context * text.NumAttentionHeads);
            }
            bytes[Projection] = tiles + sizeof(float) * (tokens * text.HiddenSize + 3L * text.VocabSize);
            return bytes;
        }
    }
}
