namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    /// <summary>Tokenization is performed at an input, language bridge or output boundary.</summary>
    public bool UsesTokenizer(LayerRange layers)
    {
        bool first = layers.Start == 0, last = layers.End == Blocks;
        if (Hybrid != null) return Hybrid.Tokenizer(layers);
        if (SpeechEncoder != null) return last && SpeechEncoder.UsesDecoder;
        if (Waveform != null) return last && Waveform.Ctc;
        if (Zipformer != null) return last && Zipformer.Decoder;
        if (Acoustic != null) return last && Acoustic.Decoder;
        if (TemporalEmbedding != null || CodecEncoder != null) return false;
        if (AxialImage != null || Depth != null || PatchVideo != null || ImageLayers != null) return false;
        if (Gated != null) return last || layers.Start <= Gated.Embedding && Gated.Embedding < layers.End;
        if (DualAttention != null) return last || layers.Start <= DualAttention.Embedding && DualAttention.Embedding < layers.End;
        bool bridge = layers.Start <= VisualLayers + 1 && VisualLayers + 1 < layers.End;
        return Family switch
        {
            PipelineFamily.Encoder or PipelineFamily.Sequence => first || last,
            PipelineFamily.Vits or PipelineFamily.Diffusion or PipelineFamily.Vision => first,
            PipelineFamily.AudioFeatures or PipelineFamily.SpeechEncoder or PipelineFamily.Conformer or
                PipelineFamily.VisionLanguage => last,
            PipelineFamily.Blip => bridge || last,
            PipelineFamily.DualEncoder => bridge && Contrastive is not { FeaturesOnly: true },
            PipelineFamily.Windowed => Windows is { WithText: true } grid && (grid.TextOnly ? first : bridge),
            PipelineFamily.Causal or PipelineFamily.Whole => true,
            _ => false
        };
    }
}
