using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    // A name present in a checkpoint is insufficient. Every low-rank target
    // must also correspond to a matrix consumed by the selected graph.
    private HashSet<string>? _declaredVideoProjections;

    private CheckpointBinding Diffusion()
    {
        string implementation = DiffusionArchitecture.Read(_config);
        if (implementation == DiffusionArchitecture.Packed && _tensors.Keys.Any(CalibratedProjection.IsScale))
            return TensorSchema.Bind(_config, CalibratedProjection.Logical(_tensors.Values).Values);
        if (GroupedCheckpoint.HasPacked(_config, _tensors.Values))
        {
            if (implementation is not (DiffusionArchitecture.Wan or DiffusionArchitecture.Ltx or DiffusionArchitecture.Packed) ||
                !ByteCheckpoint.Described(_config) ||
                _tensors.Values.Any(w => GroupedCheckpoint.IsPacked(w) || ByteCheckpoint.IsWeight(w) &&
                    (w.Dimensions.Length != 2 || !(w.Name.StartsWith("transformer.", StringComparison.Ordinal) ||
                        w.Name.StartsWith("transformer_2.", StringComparison.Ordinal)))))
                throw new NotSupportedException("The selected diffusion component uses an unsupported packed operator.");
            return GroupedCheckpoint.Bind(_config, _tensors, null);
        }
        bool joint = DiffusionArchitecture.JointVideo(implementation);
        if (!joint &&
            (!Has("vae.decoder.conv_out.weight") || !Has("vae.decoder.conv_in.weight")))
            throw new NotSupportedException(TensorProgram.Incomplete);
        bool edit = Has("vae.encoder.conv_in.weight");
        bool frame = implementation == DiffusionArchitecture.Wan && VideoConditioning(edit);
        var plan = implementation switch
        {
            DiffusionArchitecture.Parallel when edit => Model(implementation, "text-to-video", "image-to-video"),
            _ when joint => Model(implementation, "text-to-video"),
            DiffusionArchitecture.Wan when Has("transformer.patch_embedding.weight") &&
                (Has("text_encoder.shared.weight") || Has("text_encoder.encoder.embed_tokens.weight")) =>
                    frame ? Model(implementation, "text-to-video", "image-to-video") :
                    Model(implementation, "text-to-video"),
            DiffusionArchitecture.Stable when Has("unet.conv_in.weight") &&
                Has("text_encoder.text_model.embeddings.token_embedding.weight") => edit
                ? Model(implementation, "text-to-image", "image-to-image") : Model(implementation, "text-to-image"),
            DiffusionArchitecture.TemporalUnet when Has("unet.transformer_in.proj_in.weight") &&
                Has("unet.down_blocks.0.temp_convs.0.conv1.2.weight") &&
                Has("text_encoder.text_model.embeddings.token_embedding.weight") => Model(implementation, "text-to-video"),
            DiffusionArchitecture.Video when Has("unet.conv_in.weight") && Has("image_encoder.visual_projection.weight")
                && edit => Model(implementation, "image-to-video"),
            _ => throw new NotSupportedException(TensorProgram.Incomplete)
        };
        var network = PipelineNetwork.FromConfig(_config);
        if (implementation == DiffusionArchitecture.Wan || joint)
        {
            _declaredVideoProjections = LowRankProjection.Targets(_tensors.Values);
            var shape = implementation switch
            {
                DiffusionArchitecture.Wan => Denoising(frame),
                DiffusionArchitecture.Hunyuan => BindDualStream(),
                DiffusionArchitecture.GlyphVideo => BindDualStream(glyph: true),
                DiffusionArchitecture.Sana => BindAudioVideo(),
                DiffusionArchitecture.Packed => BindPackedVideo(),
                DiffusionArchitecture.Ltx => BindLtx(),
                DiffusionArchitecture.Parallel => BindParallelVideo(),
                _ => BindJointVideo()
            };
            if (_declaredVideoProjections is { Count: > 0 })
                throw new NotSupportedException("The selected adapter targets an inactive video projection.");
            if (_declaredVideoProjections != null)
            {
                // The widest input/output factor plus rank bounds one tile.
                int workspace = _tensors.Values.Where(t => LowRankProjection.IsFactor(t.Name) && t.Dimensions.Length == 2)
                    .Max(t => checked((int)(t.Dimensions[0] + t.Dimensions[1])));
                shape = shape with { AdapterWorkspace = workspace };
                if (shape.ExpertPartitionVersion.HasValue)
                    shape = shape with
                    {
                        HighNoiseFactors = _tensors.Keys.Count(n => LowRankProjection.IsFactor(n) &&
                            n.StartsWith("transformer.", StringComparison.Ordinal)),
                        LowNoiseFactors = _tensors.Keys.Count(n => LowRankProjection.IsFactor(n) &&
                            n.StartsWith("transformer_2.", StringComparison.Ordinal))
                    };
            }
            network = network with
            {
                Denoising = shape, Layers = shape.Blocks - 2, Width = Math.Max(shape.TextWidth, shape.Channels),
                Expansion = Math.Max(shape.TextExpansion, shape.Expansion), Heads = shape.TextHeads
            };
        }
        return new(plan, network, null);
    }

    private TensorProgram? Composite()
    {
        if (Prefix("patch_embed.proj.weight") is { } audio &&
            Has(audio + "layers.0.blocks.0.attention.self.relative_position_bias_table") &&
            Has(audio + "batch_norm.weight"))
            return LocalAttention(audio, true);
        if (Prefix("connector.modality_projection.proj.weight") is { } prompt &&
            Has(prompt + "vision_model.embeddings.patch_embedding.weight"))
            return PatchDecoder(prompt);
        if (Has("vision_model.embeddings.patch_embedding.weight") && Has("text_decoder.bert.embeddings.word_embeddings.weight"))
        {
            return CaptionDecoder();
        }
        if ((Has("vision_model.encoder.layers.0.self_attn.q_proj.weight") || Has("vision_model.encoder.layers.0.self_attn.qkv.weight")) &&
            (Has("text_model.encoder.layers.0.self_attn.q_proj.weight") || Has("text_model.encoder.layers.0.self_attn.qkv.weight")))
            return DualEncoder();
        return null;
    }

    private TensorProgram? Speech()
    {
        if (CodecEncoder() is { } codec) return codec;
        if (TemporalEmbedding() is { } temporal) return temporal;
        if (Has("encoder.subsampling.linear.weight") && Has("encoder.layers.0.self_attn.relative_k_proj.weight"))
            return Conformer();
        if (Has("text_encoder.embed_tokens.weight") && Has("flow.flows.0.conv_pre.weight") && Has("decoder.conv_pre.weight"))
            return VariationalSpeech();
        if (Prefix("encoder.conv1.weight") is { } speech && Has(speech + "encoder.conv2.weight") &&
            Has(speech + "encoder.embed_positions.weight") && Has(speech + "encoder.layers.0.self_attn.q_proj.weight"))
            return SpeechEncoder(speech);
        if (Prefix("encoder.layers.0.self_attn.linear_q.weight") is { } conformer &&
            Has(conformer + "encoder.layers.0.conv_module.pointwise_conv1.weight") &&
            Has(conformer + "feature_projection.projection.weight"))
            return ConformerWaveform(conformer);
        if (Prefix("feature_extractor.conv_layers.0.conv.weight") is { } stem &&
            Has(stem + "encoder.layers.0.attention.q_proj.weight"))
            return WaveformEncoder(stem);
        return null;
    }

    private TensorProgram? Vision()
    {
        if (Prefix("embeddings.patch_embeddings.proj.weight") is { } videoGrid &&
            Has(videoGrid + "layer.0.attention.query.weight") &&
            _tensors[videoGrid + "embeddings.patch_embeddings.proj.weight"].Dimensions.Length == 5)
            return VideoGrid(videoGrid);
        if (Has("mobile.stem.conv.weight") && Has("mobile.units.0.0.bn1.weight")) return MobileImage();
        if (Prefix("embeddings.patch_embeddings.weight") is { } depthwise &&
            Has(depthwise + "encoder.stages.0.layers.0.dwconv.weight"))
            return DepthwiseImage(depthwise);
        if (Prefix("stages.0.downsample_layers.0.weight") is { } integrated &&
            Has(integrated + "stages.0.layers.0.depthwise_conv.weight"))
            return DepthwiseImage(integrated, integrated: true);
        if (Prefix("embeddings.patch_embeddings.weight") is { } stemRoot && AxialImage(stemRoot) is { } axial)
            return axial;
        if (Prefix("encoder.patch_embeddings.0.proj.weight") is { } legacy &&
            Has(legacy + "encoder.block.0.0.mlp.dwconv.dwconv.weight"))
            return Pyramid(new(legacy, false));
        if (Prefix("stages.0.patch_embeddings.proj.weight") is { } grouped &&
            Has(grouped + "stages.0.blocks.0.mlp.dwconv.dwconv.weight"))
            return Pyramid(new(grouped, true));
        if (Has(ResidualTopology.Backbone + "conv1.weight") && Has("model.input_projection.weight") &&
            Has("model.query_position_embeddings.weight") && Has("class_labels_classifier.weight") &&
            Has("bbox_predictor.layers.2.weight"))
        {
            Dimension("encoder_layers", Count("model.encoder.layers.", ".self_attn.q_proj.weight"));
            Dimension("decoder_layers", Count("model.decoder.layers.", ".self_attn.q_proj.weight"));
            Dimension("d_model", Shape("model.query_position_embeddings.weight", 2)[1]);
            return Model("detr", "object-detection");
        }
        if (Prefix("embedder.embedder.convolution.weight") is { } residual &&
            Has(residual + "encoder.stages.0.layers.0.layer.0.convolution.weight"))
            return ResidualImage(residual);
        if (Has("backbone.embeddings.patch_embeddings.projection.weight") &&
            Has("neck.reassemble_stage.layers.0.projection.weight") && Has("head.conv3.weight"))
            return DenseDepth();
        if (Prefix("embeddings.patch_embeddings.projection.weight") is not { } root) return null;
        string stem = root + "embeddings.";
        const string window = "encoder.layers.0.blocks.0.attention.";
        if (Has(root + window + "self.relative_position_bias_table") || Has(root + window + "self.logit_scale") ||
            Has(root + window + "relative_position_bias.relative_position_bias_table"))
            return LocalAttention(root, false);
        if (_tensors[stem + "patch_embeddings.projection.weight"].Dimensions.Length == 5)
            return Has(stem + "cls_token") || Has(stem + "position_embeddings")
                ? LearnedVideo(root, Shape(stem + "patch_embeddings.projection.weight", 5)) : Tubelets(root);
        var patch = Shape(stem + "patch_embeddings.projection.weight", 4);
        if (Has(stem + "time_embeddings") || Has(root + "encoder.layer.0.temporal_attention.attention.qkv.weight") ||
            _config.TryGetProperty("attention_type", out var attention) && attention.ValueKind == JsonValueKind.String &&
            attention.GetString() == "space_only")
            return LearnedVideo(root, patch);
        if (AxialImage(root, learned: true) is { } grid) return grid;
        if (patch[1] == 3 && !Has(stem + "detection_tokens") && !Has(stem + "text_embeddings.word_embeddings.weight"))
        {
            foreach (string path in new[] { "layers.", "layer.", "encoder.layers.", "encoder.layer." })
            {
                string first = root + path + "0.";
                if (!Has(first + "layernorm_before.weight")) continue;
                if (Has(first + "attention.q_proj.weight")) return PatchImage(root, patch, path, nested: false);
                if (Has(first + "attention.attention.query.weight") &&
                    !Has(first + "attention.attention.relative_position_bias.relative_position_bias_table") &&
                    !Has(root + "encoder.relative_position_bias.relative_position_bias_table") &&
                    !Has(first + "lambda_1") && !Has(root + "pooler.layernorm.weight"))
                    return PatchImage(root, patch, path, nested: true);
            }
        }
        if (patch[2] != patch[3] || !Has(root + "encoder.layer.0.attention.attention.query.weight")) return null;
        Dimension("patch_size", patch[2]);
        Dimension("hidden_size", patch[0]);
        int layers = Count(root + "encoder.layer.", ".attention.attention.query.weight");
        Dimension("num_hidden_layers", layers);
        Attention("num_attention_heads", patch[0]);
        if (Has(stem + "detection_tokens")) return PatchDetector(root, patch);
        if (Has(stem + "text_embeddings.word_embeddings.weight") && Has("classifier.3.weight"))
            return Model("vilt", "visual-question-answering");
        if (patch[1] == 1 && Has(stem + "distillation_token") && _config.TryGetProperty("num_mel_bins", out _))
            return Spectrogram(root, patch, layers);
        if (Has(root + "encoder.layer.0.attention.attention.relative_position_bias.relative_position_bias_table") ||
            Has(root + "encoder.relative_position_bias.relative_position_bias_table") ||
            Has(root + "encoder.layer.0.lambda_1") || Has(root + "pooler.layernorm.weight"))
            return RelativeImage(root, patch);
        string implementation = Has(stem + "distillation_token") ? "deit" : "vit";
        return Has("classifier.weight") || Has("cls_classifier.weight") && Has("distillation_classifier.weight")
            ? Model(implementation, "image-classification", "image-feature-extraction")
            : Model(implementation, "image-feature-extraction");
    }
}
