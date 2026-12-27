using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Speech;

namespace InfiniteGPU.Compute.Planning;

public enum PipelineFamily { Whole, Vits, Encoder, Vision, SpeechEncoder, Sequence, Causal, DualEncoder, VisionLanguage, Blip, AudioFeatures, Diffusion, Residual, Detection, Pyramid, Conformer, Windowed, Spatial, Hybrid }

/// <summary>Maps the pinned model's tensor names to blocks in forward order. No Hub-supplied executable code.</summary>
public sealed partial record PipelineNetwork(PipelineFamily Family, int Layers, int Width, int Expansion, int Heads,
    int Positions, int Flows = 0, int Hop = 1, int SampleRate = 0, int VisualLayers = 0, VocoderGeometry Vocoder = default, int EncoderLayers = 0,
    DepthGeometry? Depth = null, SpatialPyramid? Pyramid = null, AcousticGeometry? Acoustic = null, WindowGeometry? Windows = null)
{
    public SpatialGeneration? Spatial { get; init; }
    public TriplaneConfiguration? Triplane { get; init; }
    public HybridPipeline? Hybrid { get; init; }
    public GroupedRows? PackedRows { get; init; }
    public PatchPrompt? PatchPrompt { get; init; }
    public GridPrompt? GridPrompt { get; init; }
    public ImageLayers? ImageLayers { get; init; }
    internal DecoderTower? LanguageRoot { get; init; }
    internal LatentAttentionGeometry? Latent { get; init; }
    private int? VisualBoundary => PatchPrompt?.Boundary ?? GridPrompt?.Boundary;
    public TextEncoderGeometry? TextEncoder { get; init; }
    public SpeechEncoderGeometry? SpeechEncoder { get; init; }
    internal const int Unused = -1;
    internal const int Shared = -2;
    internal const int BothEnds = -3;
    public int TiedStart { get; internal init; }
    internal bool TiedOutputEmbedding { get; init; }
    internal long WaveformChannelsPerStep { get; init; }
    // Each activation frame in these networks carries an independent input window. Decoder KV states
    // and spatiotemporal attention that span multiple frames must remain in their original order.
    public bool IndependentWindows(string? task) => Family switch
    {
        PipelineFamily.Hybrid => Hybrid is { ParallelMedia: true },
        PipelineFamily.Causal => Gated is { SupportsVideo: true } && task == "video-text-to-text",
        PipelineFamily.VisionLanguage => task == "video-text-to-text",
        PipelineFamily.Residual => RecurrentVideo?.Recurrent.Length == 1,
        PipelineFamily.AudioFeatures when CodecEncoder != null => CodecEncoder.Parallel,
        PipelineFamily.Vision => Spectrogram != null || PatchVideo is { Independent: true, NumFrames: > 1 },
        PipelineFamily.Encoder or PipelineFamily.Sequence or PipelineFamily.AudioFeatures or PipelineFamily.SpeechEncoder or PipelineFamily.Conformer => true,
        _ => false
    };
    public int Blocks => Family switch
    {
        PipelineFamily.Whole => 1,
        PipelineFamily.Sequence when SequenceTables is { EncoderOnly: true } => checked(Layers + 1),
        PipelineFamily.VisionLanguage when VisualBoundary is int boundary => checked(boundary + 1),
        PipelineFamily.AudioFeatures when Waveform is { Terminal: false } => checked(Layers + 1),
        PipelineFamily.Conformer when Acoustic is { Decoder: false } => checked(Layers + 1),
        PipelineFamily.Vision when AxialImage != null => AxialImage.Blocks,
        PipelineFamily.Vision when PatchVideo != null => PatchVideo.Blocks,
        PipelineFamily.Residual when DepthwiseImage != null => DepthwiseImage.Blocks,
        PipelineFamily.Residual when ResidualImage != null => ResidualImage.Blocks,
        PipelineFamily.Residual when Mobile != null => Mobile.Blocks,
        PipelineFamily.Windowed when Windows?.Image != null => Windows.ImageBlocks,
        PipelineFamily.Hybrid => Hybrid!.Blocks,
        PipelineFamily.Vits => checked(Layers + 1 + (Vocoder.Bands?.Length ?? Flows + 2)),
        _ => checked(Layers + 2)
    };

    public static PipelineNetwork FromConfig(JsonElement root)
    {
        int Read(string key, int fallback = 0) => root.TryGetProperty(key, out var v) && v.TryGetInt32(out int n) ? n : fallback;
        if (DiffusionArchitecture.IsManifest(root))
        {
            _ = DiffusionArchitecture.Read(root);
            // Conditioning, iterative denoising and decoding have disjoint weights.
            return new(PipelineFamily.Diffusion, 1, 1, 1, 1, 1);
        }
        var architecture = root.GetProperty("model_type").GetString();
        if (architecture == GridPrompt.Implementation) return GridPrompt.Read(root).Network();
        if (architecture == ImageLayers.Implementation) return ImageLayers.Read(root).Network();
        if (architecture == HybridModel.Implementation) return HybridModel.Read(root).ForTask("text-generation", 1).Network();
        if (architecture == SequenceClassifierGeometry.Implementation) return SequenceClassifierGeometry.Read(root);
        if (architecture == CodecEncoderGeometry.Implementation) return CodecEncoderGeometry.Read(root);
        if (architecture == TemporalEmbeddingGeometry.Implementation) return TemporalEmbeddingGeometry.Read(root);
        if (architecture == SpatialGeneration.Implementation) return SpatialGeneration.Read(root);
        if (architecture == TriplaneConfiguration.Implementation) return TriplaneConfiguration.Read(root);
        if (architecture == GatedDecoderGeometry.Implementation) return GatedDecoderGeometry.Read(root).Network();
        if (architecture is "zipformer" or "zapformer") return ZipformerGeometry.Read(root);
        if (architecture == RecurrentVideoGeometry.Implementation) return RecurrentVideoGeometry.Read(root);
        if (architecture is AxialImageGeometry.Implementation or AxialImageGeometry.Learned &&
            root.TryGetProperty("axial_image", out var imageGrid)) return AxialImageGeometry.Read(imageGrid);
        if (architecture is "vivit" or "timesformer" or "videomae" or VideoAttentionGrid.Implementation &&
            root.TryGetProperty("patch_video", out var patchVideo))
            return PatchVideoGeometry.Read(patchVideo);
        if (architecture == DualAttentionGeometry.Implementation) return DualAttentionGeometry.Read(root);
        if (architecture == DepthwiseImageGeometry.Implementation) return DepthwiseImageGeometry.Read(root);
        if (architecture == MobileImageGeometry.Implementation) return MobileImageGeometry.Read(root);
        if (architecture == PatchDetectionGeometry.Implementation && root.TryGetProperty("patch_detection", out var detector))
            return PatchDetectionGeometry.Read(detector);
        if (architecture is "beit" or "vit" or "deit" && root.TryGetProperty("patch_image", out var patchImage))
            return PatchImageGeometry.Read(patchImage);
        if (architecture is "clap" or "swin" && root.TryGetProperty("window_geometry", out _))
            return WindowGeometry.Read(root);
        if (architecture is "parakeet_tdt" or "parakeet_rnnt" or "parakeet_ctc" or "parakeet_encoder")
            return AcousticGeometry.Conformer(root);
        if (architecture == "segformer") return SpatialPyramid.Read(root);
        if (architecture == "depth_anything")
        {
            var backbone = FromConfig(root.GetProperty("backbone_config"));
            if (backbone.Family != PipelineFamily.Vision) throw new InvalidDataException("A visual backbone is required.");
            return DepthGeometry.Read(root, backbone);
        }
        if (architecture is "resnet" or "detr") return Convolutional(root, architecture);
        if (architecture is "idefics3" or "smolvlm" or "blip" && root.TryGetProperty("vision_config", out var image))
        {
            int depth = image.GetProperty("num_hidden_layers").GetInt32();
            int hidden = image.GetProperty("hidden_size").GetInt32();
            int grid = image.GetProperty("image_size").GetInt32() / image.GetProperty("patch_size").GetInt32();
            if (architecture == "blip" && root.TryGetProperty("architectures", out var architectures) &&
                architectures.EnumerateArray().Any(a => a.GetString() == "BlipForQuestionAnswering"))
            {
                var language = root.GetProperty("text_config");
                return new(PipelineFamily.Blip, checked(depth + 1 + language.GetProperty("num_hidden_layers").GetInt32()),
                    hidden, checked(hidden * 4), image.GetProperty("num_attention_heads").GetInt32(),
                    Math.Max(checked(grid * grid + 1), language.GetProperty("max_position_embeddings").GetInt32()),
                    VisualLayers: depth);
            }
            var prompt = root.TryGetProperty("patch_prompt", out var descriptor)
                ? descriptor.Deserialize<PatchPrompt>(HybridModel.Options) : null;
            prompt?.Validate();
            if (prompt != null && (prompt.Channels != hidden || prompt.Layers != depth || prompt.Side != grid ||
                prompt.ImageSize != image.GetProperty("image_size").GetInt32()))
                throw new InvalidDataException(TensorProgram.Incomplete);
            int visualExpansion = image.TryGetProperty("intermediate_size", out var size) && size.ValueKind == JsonValueKind.Number
                ? size.GetInt32() : checked(hidden * 4);
            return new(PipelineFamily.VisionLanguage, depth, hidden, visualExpansion,
                image.GetProperty("num_attention_heads").GetInt32(), checked(grid * grid + 1), VisualLayers: depth)
                { PatchPrompt = prompt };
        }
        if (architecture is "xclip" or "clip" or "siglip" && root.TryGetProperty("vision_config", out var vision) &&
            root.TryGetProperty("text_config", out var text))
        {
            if (root.TryGetProperty("contrastive", out var geometry)) return ContrastiveGeometry.Read(geometry);
            int visionLayers = vision.GetProperty("num_hidden_layers").GetInt32();
            int textLayers = text.GetProperty("num_hidden_layers").GetInt32();
            int dim = vision.GetProperty("hidden_size").GetInt32();
            int side = vision.GetProperty("image_size").GetInt32() / vision.GetProperty("patch_size").GetInt32();
            int frames = vision.TryGetProperty("num_frames", out var num) ? num.GetInt32() : 1;
            return new(PipelineFamily.DualEncoder, checked(visionLayers + textLayers + 1), dim, checked(4 * dim),
                vision.GetProperty("num_attention_heads").GetInt32(), checked((side * side + 2) * frames),
                VisualLayers: visionLayers);
        }
        int layers = Read("num_hidden_layers", Read("num_layers", Read("n_layers", Read("encoder_layers"))));
        int width = Read("hidden_size", Read("d_model", Read("dim", 768)));
        int expansion = Read("intermediate_size", Read("ffn_dim", Read("hidden_dim", Read("encoder_ffn_dim", checked(width * 4)))));
        int attention = Read("num_attention_heads", Read("num_heads", Read("n_heads", Read("encoder_attention_heads", 1))));
        int positions = Read("max_position_embeddings", Read("n_positions", Read("max_source_positions", int.MaxValue)));
        var family = architecture switch
        {
            "vits" => PipelineFamily.Vits,
            "bert" or "roberta" or "xlm-roberta" or "distilbert" or "electra" or "camembert" or "layoutlm"
                or "mpnet" or "albert" or "mobilebert" or "deberta" or "deberta-v2" => PipelineFamily.Encoder,
            "audio-spectrogram-transformer" or "vit" or "vilt" or "deit" or "videomae" or "beit" or "dinov2" or "vit_mae" or "swin" => PipelineFamily.Vision,
            "whisper" => PipelineFamily.SpeechEncoder,
            "wav2vec2" or "hubert" or "wavlm" => PipelineFamily.AudioFeatures,
            "t5" or "mt5" or "umt5" or "bart" or "mbart" or "marian" or "pegasus" => PipelineFamily.Sequence,
            _ => PipelineFamily.Whole
        };
        if (family == PipelineFamily.Sequence)
        {
            layers = Read("encoder_layers", Read("num_layers", layers));
            expansion = Read("encoder_ffn_dim", Read("d_ff", expansion));
            attention = Read("encoder_attention_heads", Read("num_heads", attention));
        }
        if (family == PipelineFamily.SpeechEncoder)
        {
            layers = Read("encoder_layers", layers);
            positions = Read("max_source_positions", positions);
            expansion = Read("encoder_ffn_dim", expansion);
            attention = Read("encoder_attention_heads", attention);
        }
        SpectrogramGeometry? spectrogram = null;
        if (family == PipelineFamily.Vision)
        {
            int patch = Read("patch_size", 16);
            int grid = Read("image_size", 224) / patch;
            positions = checked(grid * grid * (architecture == "vilt" ? 2 : 1) + 2 +
                (architecture == "vilt" ? Read("max_position_embeddings", 40) : 0));
            if (architecture == "videomae")
                positions = checked(grid * grid * (Read("num_frames", 16) / Read("tubelet_size", 2)));
            if (architecture == "audio-spectrogram-transformer")
            {
                spectrogram = new(Read("max_length", 1024), Read("num_mel_bins", 128), Read("num_labels", 0));
                positions = spectrogram.Positions(patch, Read("frequency_stride", 10), Read("time_stride", 10));
            }
        }
        int flows = 0, hop = 1, rate = 0;
        long waveform = 0;
        var audio = family == PipelineFamily.AudioFeatures ? WaveformGeometry.Read(root) : null;
        VocoderGeometry vocoder = default;
        if (family == PipelineFamily.AudioFeatures)
        {
            bool stacked = audio?.Conformer is { Channels: > 0 };
            hop = stacked ? WaveformConformer.Step * WaveformConformer.DefaultStride :
                root.GetProperty("conv_stride").EnumerateArray().Aggregate(1, (n, v) => checked(n * v.GetInt32()));
            if (!stacked && root.TryGetProperty("conv_dim", out var channels))
            {
                var strides = root.GetProperty("conv_stride");
                if (channels.GetArrayLength() != strides.GetArrayLength())
                    throw new InvalidDataException("Mismatched audio convolutions.");
                long step = hop;
                for (int i = 0; i < channels.GetArrayLength(); i++)
                {
                    if (strides[i].GetInt32() <= 0 || channels[i].GetInt32() <= 0)
                        throw new InvalidDataException("Invalid audio convolution.");
                    step /= strides[i].GetInt32();
                    waveform = Math.Max(waveform, checked(step * channels[i].GetInt32()));
                }
            }
            rate = Read("sampling_rate", 16000);
            if (hop < 1 || rate < 1) throw new InvalidDataException("Invalid audio encoder.");
        }
        if (family == PipelineFamily.Vits)
        {
            flows = Read("prior_encoder_num_flows", 4);
            rate = Read("sampling_rate", 16000);
            var decoder = VocoderConfiguration.Read(root);
            vocoder = decoder.Geometry();
            hop = decoder.Hop;
            if (flows < 0 || hop < 1 || rate < 1) throw new InvalidDataException("Invalid decoder configuration.");
        }
        if (layers == 0) family = PipelineFamily.Whole;
        if (layers < 0 || width < 1 || expansion < 1 || attention < 1 || positions < 1)
            throw new InvalidDataException("Invalid pipeline dimensions.");
        return new(family, layers, width, expansion, attention, positions, flows, hop, rate, Vocoder: vocoder)
        {
            WaveformChannelsPerStep = waveform,
            Waveform = audio,
            Spectrogram = spectrogram,
            TextEncoder = family == PipelineFamily.Encoder ? TextEncoderGeometry.Read(root, architecture) : null,
            SpeechEncoder = family == PipelineFamily.SpeechEncoder ? SpeechEncoderGeometry.Read(root) : null
        };
    }

    public int BlockFor(string name)
    {
        if (PackedRows != null) name = PackedRows.WeightOf(name);
        if (Hybrid != null) return Hybrid.BlockOf(name);
        if (PatchPrompt != null) return PatchPrompt.BlockOf(name);
        if (GridPrompt != null) return GridPrompt.BlockOf(name);
        if (SpeechEncoder?.OutputBlock(name, Blocks - 1) is int speechBlock) return speechBlock;
        if (Waveform?.OutputBlock(name, Blocks - 1) is int waveBlock) return waveBlock;
        if (Spectrogram != null && SpeechTask == "audio-feature-extraction" &&
            name.StartsWith("classifier.", StringComparison.Ordinal)) return Unused;
        if (SequenceClassifier != null) return ClassifierBlock(name, SequenceClassifier);
        if (SequenceTables != null) return SequenceTables.BlockOf(name, Layers);
        if (CodecEncoder != null) return CodecEncoder.BlockOf(name);
        if (TemporalEmbedding != null) return TemporalBlock(name, TemporalEmbedding);
        if (Spatial != null) return Spatial.BlockOf(name);
        if (Triplane != null) return Triplane.BlockOf(name);
        if (Gated != null) return GatedBlock(name, Gated);
        if (Family == PipelineFamily.Causal)
        {
            if (Latent?.Loop is { } loop && name.StartsWith(loop.GatePrefix, StringComparison.Ordinal)) return 1 + loop.Start;
            if (RotaryWeights.Includes(name)) return Shared;
            if (LanguageRoot != null && !name.StartsWith(LanguageRoot.Root, StringComparison.Ordinal) &&
                name != LanguageRoot.Head) return Unused;
            string root = LanguageRoot?.Root ?? "model.";
            if (name.StartsWith(root, StringComparison.Ordinal) &&
                name.AsSpan(root.Length) is "embed_tokens.weight" or "embeddings.weight" or "embed_tokens.scales" or "embed_tokens.biases") return 0;
            if (Layer(name, root + "layers.") is int index)
                return Latent != null && (uint)(index - Layers) < Latent.PredictionLayers ? Unused : checked(1 + index);
            return Blocks - 1;
        }
        if (Zipformer != null) return Zipformer.BlockOf(name);
        if (RecurrentVideo != null) return RecurrentVideo.BlockOf(name);
        if (PatchVideo != null) return PatchVideo.BlockOf(name);
        if (Depth?.Backbone != null) return Depth.BlockOf(name, Blocks - 1);
        if (AxialImage != null) return AxialImage.BlockOf(name);
        if (DualAttention != null) return DualAttention.BlockOf(name);
        if (DepthwiseImage != null) return DepthwiseImage.BlockOf(name);
        if (ResidualImage != null) return ResidualImage.BlockOf(name);
        if (Mobile != null) return Mobile.BlockOf(name);
        if (PatchDetection != null) return PatchDetection.BlockOf(name);
        if (PatchImage != null) return PatchImage.BlockOf(name);
        if (Family == PipelineFamily.Whole) return 0;
        if (Pyramid != null) return PyramidBlock(name, Pyramid);
        if (Windows != null) return WindowBlock(name, Windows);
        if (Family is PipelineFamily.Residual or PipelineFamily.Detection) return ConvolutionBlock(name);
        if (Family == PipelineFamily.Diffusion)
        {
            if (TextConditionOnly && (name.StartsWith("vae.encoder.", StringComparison.Ordinal) ||
                name.StartsWith("vae.quant_conv.", StringComparison.Ordinal))) return Unused;
            if (Denoising != null) return Denoising.BlockOf(name);
            if (name.StartsWith("unet.", StringComparison.Ordinal) ||
                name.StartsWith("transformer.", StringComparison.Ordinal)) return 1;
            if (name.StartsWith("vae.decoder.", StringComparison.Ordinal) ||
                name.StartsWith("vae.post_quant_conv.", StringComparison.Ordinal)) return 2;
            return 0;
        }
        if (Family == PipelineFamily.Vits)
        {
            if (name.StartsWith("posterior_encoder.", StringComparison.Ordinal) ||
                name.StartsWith("duration_predictor.post_", StringComparison.Ordinal)) return Unused;
            if (name == "embed_speaker.weight") return Shared;
            if (name.StartsWith("text_encoder.embed_tokens.", StringComparison.Ordinal)) return 0;
            if (Layer(name, "text_encoder.encoder.layers.") is int encoder) return checked(1 + encoder);
            if (name.StartsWith("text_encoder.project.", StringComparison.Ordinal) ||
                name.StartsWith("duration_predictor.", StringComparison.Ordinal)) return Layers + 1;
            if (Layer(name, "flow.flows.") is int flow) return checked(Layers + 1 + Flows - flow);
            if (Vocoder.Bands != null)
            {
                int first = checked(Layers + 2 + Flows);
                if (name.StartsWith("decoder.conv_pre.", StringComparison.Ordinal) ||
                    name.StartsWith("decoder.cond.", StringComparison.Ordinal)) return first;
                if (Layer(name, "decoder.upsampler.") is int step) return checked(first + 1 + step);
                if (Layer(name, "decoder.resblocks.") is int residual) return checked(first + 1 + residual / Vocoder.Residuals);
            }
            return Blocks - 1;
        }
        if (Family is PipelineFamily.VisionLanguage or PipelineFamily.Blip)
        {
            if (Family == PipelineFamily.Blip)
            {
                if (Layer(name, "text_encoder.encoder.layer.") is int layer) return checked(VisualLayers + 2 + layer);
                if (name.StartsWith("text_encoder.embeddings.", StringComparison.Ordinal) ||
                    name.StartsWith("vision_model.post_layernorm.", StringComparison.Ordinal)) return VisualLayers + 1;
            }
            if (name.Contains("vision_model.embeddings.", StringComparison.Ordinal)) return 0;
            if (Layer(name, "vision_model.encoder.layers.") is int visual) return visual + 1;
            return Blocks - 1;
        }
        if (Family == PipelineFamily.DualEncoder)
        {
            if (Contrastive != null && name.EndsWith(".position_ids", StringComparison.Ordinal)) return Unused;
            if (name.StartsWith("vision_model.embeddings.", StringComparison.Ordinal) ||
                name.StartsWith("vision_model.pre_", StringComparison.Ordinal)) return 0;
            if (Layer(name, "vision_model.encoder.layers.") is int visual) return visual + 1;
            if (name.StartsWith("vision_model.post_", StringComparison.Ordinal) ||
                name.StartsWith("visual_projection.", StringComparison.Ordinal) ||
                name.StartsWith("vision_model.head.", StringComparison.Ordinal) ||
                name.StartsWith("mit.", StringComparison.Ordinal)) return VisualLayers + 1;
            if (Contrastive is { FeaturesOnly: true }) return Unused;
            if (Layer(name, "text_model.encoder.layers.") is int text) return checked(VisualLayers + 2 + text);
            if (name.StartsWith("text_model.embeddings.", StringComparison.Ordinal) ||
                name.StartsWith("prompts_visual", StringComparison.Ordinal)) return VisualLayers + 1;
            return Blocks - 1;
        }
        if (Family is PipelineFamily.Encoder or PipelineFamily.Vision)
        {
            if (TextEncoder?.Bias is TextPositionBias.RelativeKey or TextPositionBias.RelativeKeyQuery &&
                name.EndsWith("embeddings.position_embeddings.weight", StringComparison.Ordinal)) return Unused;
            if (TiedOutputEmbedding && name.EndsWith("embeddings.word_embeddings.weight", StringComparison.Ordinal))
                return BothEnds;
            if (name.Contains("embeddings.", StringComparison.Ordinal) || name.StartsWith("embeddings_project.", StringComparison.Ordinal)
                || name.Contains(".embeddings_project.", StringComparison.Ordinal) || name.StartsWith("embeddings_projection.", StringComparison.Ordinal))
                return 0;
            if (name.Contains("relative_attention_bias.", StringComparison.Ordinal)) return Shared;
            if ((Layer(name, "encoder.layer.") ?? Layer(name, "transformer.layer.")) is int layer)
                return checked(1 + layer);
        }
        if (Family == PipelineFamily.Conformer)
        {
            if (name.EndsWith(".num_batches_tracked", StringComparison.Ordinal)) return Unused;
            if (Layer(name, "encoder.layers.") is int block) return checked(1 + block);
            if (name.StartsWith("encoder.subsampling.", StringComparison.Ordinal)) return 0;
            return Acoustic is { Decoder: false } ? Unused : Blocks - 1;
        }
        if (Family == PipelineFamily.AudioFeatures)
        {
            if (Layer(name, "encoder.layers.") is int block) return checked(1 + block);
            if (name == "layer_weights" || name.Contains("encoder.layer_norm.", StringComparison.Ordinal)) return Shared;
            if (name.Contains("feature_extractor.", StringComparison.Ordinal) ||
                name.Contains("feature_projection.", StringComparison.Ordinal) ||
                name.Contains("encoder.pos_conv_embed.", StringComparison.Ordinal)) return 0;
            if (name.EndsWith("masked_spec_embed", StringComparison.Ordinal)) return Unused;
        }
        if (Family is PipelineFamily.SpeechEncoder or PipelineFamily.Sequence)
        {
            if (Family == PipelineFamily.Sequence &&
                (name.Contains("encoder.final_layer_norm.", StringComparison.Ordinal) ||
                 name.Contains("encoder.layer_norm.", StringComparison.Ordinal))) return Blocks - 2;
            if ((Layer(name, "encoder.layers.") ?? Layer(name, "encoder.block.")) is int layer)
                return name.Contains("relative_attention_bias.", StringComparison.Ordinal) ? Shared : checked(1 + layer);
            if (name.EndsWith("shared.weight", StringComparison.Ordinal)) return BothEnds;
            if (name.StartsWith("feature_", StringComparison.Ordinal) || name.Contains("encoder.conv", StringComparison.Ordinal)
                || name.Contains("encoder.embed", StringComparison.Ordinal) || name.Contains("encoder.pos_conv", StringComparison.Ordinal)
                || name.Contains("encoder.layernorm_embedding", StringComparison.Ordinal)) return 0;
        }
        return Blocks - 1;
    }

    internal static int? Layer(string name, string marker)
    {
        int start = name.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return null;
        ReadOnlySpan<char> tail = name.AsSpan(start + marker.Length);
        int period = tail.IndexOf('.');
        return period > 0 && int.TryParse(tail[..period], out int n) && n >= 0
            ? n : throw new InvalidDataException("Invalid layer index.");
    }

    public bool Includes(string name, LayerRange layers)
    {
        int block = BlockFor(name);
        if (block == Shared && Zipformer != null) return Zipformer.UsesShared(name, layers);
        if (block == Shared && SequenceClassifier != null) return UsesSequenceBias(name, layers);
        if (block == Shared && SequenceTables != null) return layers.Start <= Layers && layers.End > 1;
        if (block == Shared && Family == PipelineFamily.Vits)
            return layers.Start <= Layers + 2 + Flows && layers.End > Layers + 1;
        if (block == Shared && Denoising != null) return layers.Start < Denoising.Denoise && layers.End > 1;
        if (block == Shared && PatchImage != null) return layers.Start <= PatchImage.Layers && layers.End > 1;
        if (block == Shared && Waveform != null && name != "layer_weights")
            return layers.Start <= Layers && layers.End > 1;
        return block == Shared || block == BothEnds && (layers.Start <= TiedStart && TiedStart < layers.End || layers.End == Blocks) ||
            block >= layers.Start && block < layers.End;
    }

    public PipelineLayout Measure(IReadOnlyCollection<WeightSlice> tensors, long metadataBytes, DecoderConfig? decoder = null)
    {
        if ((uint)TiedStart >= Blocks) throw new InvalidDataException("Invalid tied weight position.");
        if (PatchDetection?.Positions != null || ImageLayout != null)
            tensors = StageIndex(tensors as WeightSlice[] ?? tensors.ToArray());
        if (Family == PipelineFamily.Detection && VisualLayers == 0)
            return DetectBackbone(tensors.Select(t => t.Name)).Measure(tensors, metadataBytes);
        if (Blocks > tensors.Count + 2) throw new InvalidDataException("Missing layer weights.");
        if (Gated != null) return MeasureGated(tensors, metadataBytes);
        var blocks = new BlockFootprint[Blocks];
        BlockFootprint shared = default, tied = default;
        long rowScratch = 0;
        var matrices = new HashSet<MatrixOperand>();
        var projections = new List<ProjectionCost>();
        var sections = TensorBlocks.For(this);
        // Use the verified storage plan. A packed row is expanded exactly once, with its
        // coefficients read alongside it. Only the original on-disk bytes cross the network.
        var packedTensors = PackedRows != null ? PackedRows.Bind(tensors) :
            decoder == null || decoder.Storage?.Packing == null && decoder.Hybrid?.Packing == null ? null :
            WeightLayout.ForStage(decoder.Shape, new(0, decoder.NumHiddenLayers), false)
                .ToDictionary(t => t.Name, StringComparer.Ordinal);
        var index = Hybrid?.Model.Text.Compressed == true ? new BlockMatrixIndex(tensors) : null;
        var calibrated = Denoising?.Packed != null && tensors.Any(t => CalibratedProjection.IsScale(t.Name)) ?
            CalibratedProjection.Logical(tensors) : null;
        var filters = new ProjectionTiles.Filters(Family, ImageLayers, DepthwiseImage, RecurrentVideo?.Stem);
        foreach (WeightSlice tensor in tensors)
        {
            int block = BlockFor(tensor.Name);
            if (block == Unused) continue;
            if (block >= Blocks) throw new InvalidDataException("Model layer exceeds the configured depth.");
            var physical = packedTensors?.GetValueOrDefault(tensor.Name);
            var compressed = index?.For(tensor.Name);
            if (compressed is not null && BlockFor(compressed.Values.Name) != block)
                throw new InvalidDataException("A quantization scale cannot be placed separately.");
            long elements = tensor.Dimensions.Aggregate(1L, (n, d) => checked(n * d));
            int width = tensor.DType switch
            {
                "F32" or "I32" => 4, "F16" or "BF16" => 2, "F64" or "I64" => 8, "I8" or "U8" => 1,
                "U32" when physical?.Packing != null => 4,
                "F8_E4M3" when compressed != null || physical?.Packing is { Scaled: true } => 1,
                "F8_E4M3" when calibrated != null && CalibratedProjection.IsScale(tensor.Name) => 1,
                _ => throw new NotSupportedException($"Unsupported weight encoding {tensor.DType}.")
            };
            if (checked(elements * width) != tensor.Length) throw new InvalidDataException("Invalid model tensor shape.");
            if (physical?.Packing is { Scaled: false } encoding) elements = checked(elements * 32) / encoding.Bits;
            var projection = calibrated?.GetValueOrDefault(tensor.Name);
            if (projection != null && projection != tensor)
            {
                elements = projection.Length / sizeof(float);
                rowScratch = Math.Max(rowScratch, 3 * PipelinePlanner.ConversionBufferBytes);
            }
            if (tensor.Ggml is { } encodingType)
            {
                // In-band scales: at most one encoded and one decoded tile plus native conversion
                // space. A single unusually wide row may exceed the normal buffer size.
                long row = GgmlRows.Columns(tensor, encodingType) * (long)sizeof(float);
                rowScratch = Math.Max(rowScratch, 3 * Math.Max(row, PipelinePlanner.ConversionBufferBytes));
            }
            bool retained = tensor.Ggml == null && compressed == null && physical?.Auxiliary != true &&
                (calibrated == null || projection != null);
            long resident = retained ? checked(elements * sizeof(float)) : 0;
            if (tensor.Name.EndsWith(".weight_v", StringComparison.Ordinal) ||
                tensor.Name.EndsWith(".parametrizations.weight.original1", StringComparison.Ordinal))
                resident = checked(resident * 2);
            if (retained && tensor.Dimensions is [var rows, > 0] && rows > 0)
            {
                if (physical?.Packing is { Channels: true } channels) rows = channels.LogicalDimensions(physical).Rows;
                else if (projection != null && projection != tensor) rows = projection.Dimensions[0];
                long columns = elements / rows;
                matrices.Add(new(block, columns, rows));
                // Language decoders have their own storage and memory policy. A compound vision
                // model opens the decoder only in its final block.
                if (Family is not (PipelineFamily.Causal or PipelineFamily.Whole) &&
                    (Family != PipelineFamily.VisionLanguage || block != Blocks - 1 || DualAttention != null) &&
                    ProjectionTiles.ResidentBytes(physical?.Packing is { Channels: false }
                        ? tensor with { DType = "F32", Dimensions = [rows, columns] } : projection ?? tensor, out bool newer) is > 0 and var bytes)
                    projections.Add(new(block, bytes, columns, newer));
            }
            else if (retained && tensor.Dimensions.Length is 3 or 4 or 5 &&
                filters.ResidentBytes(tensor) is > 0 and var filterBytes)
                projections.Add(new(block, filterBytes, elements / tensor.Dimensions[0], true, (int)tensor.Dimensions[0]));
            var cost = new BlockFootprint(resident, tensor.Length);
            sections?.Include(block, tensor, cost);
            if (block == Shared) shared += cost;
            else if (block == BothEnds)
            {
                tied += cost;
                blocks[TiedStart] += cost;
                blocks[^1] += cost;
            }
            else blocks[block] += cost;
        }
        shared += new BlockFootprint(rowScratch, 0);
        return new(this, blocks, shared, metadataBytes,
            Family == PipelineFamily.Diffusion ? DiffusionLayout.Measure(tensors, Denoising) : null)
        {
            Matrices = matrices.ToArray(), Tied = tied, Projections = projections.ToArray(), Sections = sections,
            Feedback = VisualBoundary is int boundary && decoder != null ? new(boundary, decoder.Shape, 0) : null
        };
    }
}

public readonly record struct BlockFootprint(long Resident, long Transfer)
{
    public static BlockFootprint operator +(BlockFootprint a, BlockFootprint b) =>
        new(checked(a.Resident + b.Resident), checked(a.Transfer + b.Transfer));
}

internal readonly record struct MatrixOperand(int Block, long Input, long Output);

public sealed partial record PipelineLayout(PipelineNetwork Network, BlockFootprint[] Blocks, BlockFootprint Shared, long MetadataBytes,
    DiffusionLayout? Diffusion = null)
{
    internal BlockFootprint Tied { get; init; }
    // A sliced encoder leaves assembly to the downstream language cohort. Its last block
    // produces one projected activation per window, just like every interior block.
    internal bool ProjectsWindows { get; init; }
    internal int SerialTail => ProjectsWindows ? 0 : 1;
    internal int[]? AllowedEnds { get; init; }
    internal int? CompactTiedStart { get; init; }
    public AutoregressiveTail? Feedback { get; init; }
    internal MatrixOperand[] Matrices { get; init; } = [];
    internal ProjectionCost[] Projections { get; init; } = [];
    internal int AllocationMarginPercent { get; init; }

    /// <summary>Reserve room for native allocation alignment and transient weight packing.
    /// The transfer size is unchanged. Apply the same adjustment to tied and shared tensors.</summary>
    public PipelineLayout WithAllocationMargin(int percent)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(percent);
        if (percent == 0) return this;
        BlockFootprint Adjust(BlockFootprint cost) =>
            cost with { Resident = checked(cost.Resident + (long)Math.Ceiling(cost.Resident * (decimal)percent / 100)) };
        return this with
        {
            Blocks = Blocks.Select(Adjust).ToArray(), Shared = Adjust(Shared), Tied = Adjust(Tied),
            AllocationMarginPercent = percent,
            Feedback = Feedback == null ? null : Feedback with { AllocationMarginPercent = percent }
        };
    }

    /// <summary>Cut at the projected media boundary. The cooperative decoder accounts for its
    /// own weights and tokenizer. The encoder still uses the original checkpoint block numbers.</summary>
    public PipelineLayout Encoder(int boundary)
    {
        bool sequence = Network.Family == PipelineFamily.Sequence && Network.SequenceClassifier == null;
        int? split = Network.Hybrid?.Bridge ?? Network.Gated?.Embedding ?? Network.PatchPrompt?.Boundary ??
            Network.GridPrompt?.Boundary ?? (Network.SpeechEncoder is { UsesDecoder: true } || sequence ? Blocks.Length - 1 : (int?)null);
        if (boundary < 1 || boundary >= Blocks.Length || Tied != default && !sequence && Network.TiedStart < boundary ||
            boundary != split)
            throw new ArgumentOutOfRangeException(nameof(boundary));
        // A sequence encoder keeps its own input table. If the table belongs to
        // both ends of a text decoder, neither occurrence belongs to the media tower.
        int EncoderBlock(int block) => block == PipelineNetwork.BothEnds ? Network.TiedStart : block;
        return this with
        {
            Blocks = Blocks[..boundary], Feedback = null, ProjectsWindows = true, Tied = default,
            Matrices = Matrices.Where(m => EncoderBlock(m.Block) < boundary).Select(m => m with { Block = EncoderBlock(m.Block) }).ToArray(),
            Projections = Projections.Where(p => EncoderBlock(p.Block) < boundary).Select(p => p with { Block = EncoderBlock(p.Block) }).ToArray()
        };
    }

    /// <summary>Plan only the one-way operations after the recurrent output head, counting
    /// blocks from zero in DevicePlanner. The caller restores the checkpoint offset.</summary>
    public PipelineLayout Codec()
    {
        if (Network.Hybrid is not { Speaking: true, Projection: 0 } || Blocks.Length < 2 || Tied != default)
            throw new InvalidOperationException("Missing codebook boundary.");
        return this with
        {
            Blocks = Blocks[1..], Feedback = null,
            Matrices = Matrices.Where(m => m.Block != 0).Select(m =>
                m.Block < 0 ? m : m with { Block = m.Block - 1 }).ToArray(),
            Projections = Projections.Where(p => p.Block != 0).Select(p =>
                p.Block < 0 ? p : p with { Block = p.Block - 1 }).ToArray()
        };
    }

    public long MatrixWorkspace(LayerRange range, long rows, long limit)
    {
        if (limit <= 0) return 0;
        long reservation = 0;
        foreach (var matrix in Matrices)
        {
            if (matrix.Block >= 0 && (matrix.Block < range.Start || matrix.Block >= range.End)) continue;
            var shape = new MatrixShape(rows, matrix.Input, matrix.Output);
            reservation = Math.Max(reservation, shape.Reserve(limit));
        }
        return reservation;
    }
}
