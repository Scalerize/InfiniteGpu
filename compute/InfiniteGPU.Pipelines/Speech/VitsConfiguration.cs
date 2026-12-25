using InfiniteGPU.Compute.Speech;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed record VitsConfiguration : VocoderConfiguration
{
    public int HiddenSize { get; init; } = 192;
    public int NumAttentionHeads { get; init; } = 2;
    public int NumHiddenLayers { get; init; } = 6;
    public string HiddenAct { get; init; } = "relu";
    public double LayerNormEps { get; init; } = 1e-5;
    public bool UseStochasticDurationPrediction { get; init; } = true;
    public int DurationPredictorNumFlows { get; init; } = 4;
    public int DurationPredictorFlowBins { get; init; } = 10;
    public float DurationPredictorTailBound { get; init; } = 5;
    public int DepthSeparableNumLayers { get; init; } = 3;
    public float NoiseScaleDuration { get; init; } = 0.8f;
    public float NoiseScale { get; init; } = 0.667f;
    public float SpeakingRate { get; init; } = 1;
    public int SamplingRate { get; init; } = 16000;
    public float LeakyReluSlope { get; init; } = 0.1f;
}

internal sealed record VitsTokens
{
    public bool AddBlank { get; init; } = true;
    public bool Normalize { get; init; } = true;
    public bool Phonemize { get; init; }
    public bool IsUroman { get; init; }
    public string? Language { get; init; }
}
