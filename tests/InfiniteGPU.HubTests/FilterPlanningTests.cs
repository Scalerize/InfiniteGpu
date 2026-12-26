using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class FilterPlanningTests
{
    private const long MiB = 1 << 20;

    private static WeightSlice Weight(string name, params long[] dimensions) =>
        new(name + ".weight", "fixture", 0, dimensions.Aggregate(2L, (n, d) => n * d), "BF16", dimensions);

    [Theory]
    [InlineData("visual.blocks.9.mlp.linear_fc1")]
    [InlineData("visual.blocks.4.mlp.linear_fc2")]
    [InlineData("visual.blocks.4.attn.proj")]
    [InlineData("visual.merger.proj")]
    [InlineData("visual.merger.linear_fc2")]
    [InlineData("wav2vec2.encoder.layers.2.feed_forward.intermediate_dense")]
    [InlineData("wavlm.encoder.layers.0.ffn2.output_dense")]
    [InlineData("encoder.layers.1.self_attn.linear_k")]
    [InlineData("encoder.layers.0.self_attn.linear_pos")]
    [InlineData("encoder_projector")]
    [InlineData("decoder.decoder_projector")]
    [InlineData("joint.head")]
    [InlineData("text_model.head")]
    [InlineData("wavlm.encoder.layers.2.attention.gru_rel_pos_linear")]
    [InlineData("encoder.encoders.0.layers.1.self_attn.qkp_in_proj")]
    [InlineData("joiner.output_linear")]
    [InlineData("joiner.decoder_proj")]
    [InlineData("decoder.conv2_in")]
    [InlineData("encoder_embed.out")]
    [InlineData("qa_outputs")]
    [InlineData("projector")]
    [InlineData("class_labels_classifier.layers.2")]
    [InlineData("bbox_predictor.layers.3")]
    [InlineData("encoder.layers.1.blocks.0.attention.self.continuous_position_bias_mlp.0")]
    [InlineData("model.vision_tower.patchifier")]
    [InlineData("model.image_projection")]
    [InlineData("audio_tokenizer.quantizer.project_out")]
    [InlineData("audio_tokenizer.from_quantizer")]
    [InlineData("audio_tokenizer.decoder.lin")]
    [InlineData("vision_model.encoder.layers.2.message_fc")]
    [InlineData("vision_model.encoder.layers.2.message_attn.projection")]
    [InlineData("mit.encoder.layers.2.self_attn.projection")]
    [InlineData("prompts_generator.decoder.1.cross_attn.proj")]
    [InlineData("prompts_generator.decoder.1.mlp.3")]
    [InlineData("unet.mid_block.resnets.0.time_emb_proj")]
    [InlineData("unet.down_blocks.0.attentions.1.proj_in")]
    [InlineData("backbone.proj_in")]
    public void NewLinearRolesKeepLegacyReservations(string name)
    {
        var matrix = Weight(name, 2048, 1024);
        Assert.Equal(8 * MiB, ProjectionTiles.ResidentBytes(matrix));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(matrix, false));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(matrix with { Dimensions = [2048, 1024, 1] }));
    }

    [Fact]
    public void OnlyVerifiedDenseFiltersAreEligible()
    {
        var kernel = Weight("vae.decoder.up_blocks.0.resnets.0.conv1", 256, 512, 3, 3, 3);
        Assert.Equal(2 * kernel.Length, ProjectionTiles.ResidentBytes(kernel));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(kernel, false));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(kernel with { DType = "I32" }));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(kernel with { Dimensions = [1, int.MaxValue, 3, 3] }));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(Weight("other.conv1", 256, 128, 3, 3)));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(Weight("vae.decoder.norm", 256, 128, 3, 3)));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(Weight("encoder.stacks.0.attention.linear_pos", 2048, 512)));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(Weight("bbox_predictor.layers.x", 2048, 512)));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(Weight("decoder.embedding", 2048, 512)));
    }

    [Theory]
    [InlineData(PipelineFamily.Residual, "resnet.encoder.stages.1.layers.2.layer.1.convolution")]
    [InlineData(PipelineFamily.Residual, "mobile.blocks.1.conv_dw")]
    [InlineData(PipelineFamily.Residual, "mobile.mask.conv_aspp.convolution")]
    [InlineData(PipelineFamily.Residual, "backbone.layer2.3.downsample.0")]
    [InlineData(PipelineFamily.Detection, "model.backbone.conv_encoder.model.layer2.1.conv3")]
    [InlineData(PipelineFamily.Detection, "model.input_projection")]
    [InlineData(PipelineFamily.Pyramid, "segformer.encoder.patch_embeddings.0.proj")]
    [InlineData(PipelineFamily.Pyramid, "mit.stages.0.patch_embeddings.proj")]
    [InlineData(PipelineFamily.Pyramid, "mit.stages.0.blocks.0.attention.sequence_reduction.sequence_reduction")]
    [InlineData(PipelineFamily.Pyramid, "segformer.encoder.block.0.0.attention.self.sr")]
    [InlineData(PipelineFamily.Pyramid, "segformer.encoder.block.0.0.mlp.dwconv.dwconv")]
    [InlineData(PipelineFamily.Pyramid, "decode_head.linear_fuse")]
    [InlineData(PipelineFamily.Pyramid, "decode_head.classifier")]
    [InlineData(PipelineFamily.SpeechEncoder, "model.encoder.conv2", true)]
    [InlineData(PipelineFamily.SpeechEncoder, "encoder.conv1", true)]
    [InlineData(PipelineFamily.Vits, "text_encoder.encoder.layers.0.feed_forward.conv_1", true)]
    [InlineData(PipelineFamily.Vits, "duration_predictor.conv_dds.convs_dilated.0", true)]
    [InlineData(PipelineFamily.Vits, "flow.flows.3.wavenet.in_layers.1", true)]
    [InlineData(PipelineFamily.Vits, "decoder.resblocks.3.convs1.1", true)]
    public void FilterRolesAreSpecificToTheGraphAndRank(PipelineFamily family, string name, bool audio = false)
    {
        var image = Weight(name, 512, 1024, 3, 3);
        var speech = Weight(name, 512, 1024, 3);
        var filter = audio ? speech : image;
        var roles = new ProjectionTiles.Filters(family);
        Assert.Equal(2 * filter.Length, roles.ResidentBytes(filter));
        Assert.Equal(0, roles.ResidentBytes(audio ? image : speech));
        Assert.Equal(0, roles.ResidentBytes(filter with { DType = "I32" }));
        Assert.Equal(0, new ProjectionTiles.Filters(PipelineFamily.Whole).ResidentBytes(filter));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(filter, false));
    }

    [Fact]
    public void IndexedAndPermutedKernelsKeepTheirFullReservation()
    {
        var residual = new ProjectionTiles.Filters(PipelineFamily.Residual);
        Assert.Equal(0, residual.ResidentBytes(Weight("mobile.mask.conv_projection.convolution", 512, 1024, 1, 1)));
        var stem = Weight("backbone.0", 128, 3, 7, 7);
        Assert.Equal(0, residual.ResidentBytes(stem));
        Assert.Equal(2 * stem.Length, new ProjectionTiles.Filters(PipelineFamily.Residual,
            recurrentStem: "backbone.0").ResidentBytes(stem));
        var vits = new ProjectionTiles.Filters(PipelineFamily.Vits);
        Assert.Equal(0, vits.ResidentBytes(Weight("decoder.upsampler.0", 512, 1024, 8)));
        var decoder = Weight("decoder.conv_pre", 512, 1024, 7);
        Assert.Equal(0, vits.ResidentBytes(decoder with { Name = "decoder.conv_pre.weight_v" }));
        var depthwise = new DepthwiseImageGeometry("net.", 8, 8, 4, 64,
            [new("net.stage.0.", 64, 7, 256, true)], 0);
        var units = new ProjectionTiles.Filters(PipelineFamily.Residual, depthwise: depthwise);
        var dw = Weight("net.stage.0.dwconv", 64, 1, 7, 7);
        Assert.Equal(2 * dw.Length, units.ResidentBytes(dw));
        Assert.Equal(0, units.ResidentBytes(Weight("net.stage.0.grn", 1, 1, 1, 256)));

        var layer = new ImageLayer(ImageOperation.Convolution, "filter", new(4, 4, 4),
            Kernel: new("filter", KernelLayout.OutputInputSpatial, false));
        var transposed = layer with { Kernel = new("filter", KernelLayout.SpatialInputOutput, false) };
        var ohwi = layer with { Kernel = new("filter", KernelLayout.OutputSpatialInput, false) };
        var weights = Weight("filter", 4, 4, 4, 4);
        long Bytes(params ImageLayer[] layers) => new ProjectionTiles.Filters(PipelineFamily.Whole,
            new(new(4, 4, 4), layers)).ResidentBytes(weights);
        Assert.Equal(2 * weights.Length, Bytes(layer, layer));
        Assert.Equal(2 * weights.Length, Bytes(ohwi, layer));
        Assert.Equal(0, Bytes(ohwi, transposed));
        Assert.Equal(0, Bytes(layer, transposed));
        Assert.Equal(0, Bytes(transposed, layer));
    }

    [Theory]
    [InlineData(PipelineFamily.Residual, "resnet.encoder.stages.0.layers.0.layer.1.convolution")]
    [InlineData(PipelineFamily.Detection, "model.backbone.conv_encoder.model.layer1.0.conv1")]
    [InlineData(PipelineFamily.Pyramid, "segformer.encoder.block.0.0.attention.self.sr")]
    [InlineData(PipelineFamily.Whole, "custom.kernel")]
    [InlineData(PipelineFamily.SpeechEncoder, "model.encoder.conv2")]
    [InlineData(PipelineFamily.Vits, "text_encoder.encoder.layers.0.feed_forward.conv_1")]
    public void ConvolutionStagesUseV4OnlyForTheFallback(PipelineFamily family, string name)
    {
        bool audio = family is PipelineFamily.SpeechEncoder or PipelineFamily.Vits;
        var kernel = audio ? Weight(name, 512, 1024, 9) : Weight(name, 512, 1024, 3, 3);
        var model = new PipelineNetwork(family, 1, 1, 1, 1, 1, VisualLayers: 1)
        {
            ImageLayers = family != PipelineFamily.Whole ? null : new(new(1024, 3, 3),
                [new(ImageOperation.Convolution, name, new(512, 1, 1),
                    Kernel: new(name, KernelLayout.OutputInputSpatial, false))]),
            Pyramid = family != PipelineFamily.Pyramid ? null : new([1], [1024], [1], [3], [1], [1], 0, 0, 3, 3)
        };
        var layout = model.Measure([kernel, Weight("classifier", 1)], 0);
        var projection = Assert.Single(layout.Projections);
        Assert.Equal(512, projection.Filters);
        Assert.Equal(2 * kernel.Length, projection.Bytes);
        Assert.True(projection.Extended);
        var workspace = Enumerable.Repeat(2 * MiB, model.Blocks).ToArray();
        var small = new PipelineDevice(Guid.NewGuid(), 7 * MiB, 64 * MiB, 1, 100, 1, false);
        var modern = small with { Id = Guid.NewGuid(), SupportsTensorSections = true };
        DeviceStage Plan(params PipelineDevice[] pcs) =>
            new DevicePlanner(layout, 0, workspace, pcs, 0, 0).PlanWithStreaming(0, 1, 1, 1).Single();
        Assert.Throws<StageCapacityException>(() => Plan(small));
        var stage = Plan(small, modern);
        Assert.Equal(modern.Id, stage.PreferredDevice);
        Assert.True(stage.ExtendedStreaming);
        Assert.Equal(projection.Bytes, stage.StreamFromBytes);
        Assert.Equal(6 * MiB + sizeof(float), stage.Stage.MemoryBytes);
        Assert.Equal(kernel.Length + 2, stage.Stage.DownloadBytes);
        var full = Plan(small with { MemoryBytes = 48 * MiB }, modern);
        Assert.False(full.ExtendedStreaming);
        Assert.Equal(small.Id, full.PreferredDevice);
    }

    [Fact]
    public void LargeInputOrOutputChannelsCountAgainstTheSameReservation()
    {
        const long columns = 2 * MiB;
        var largeRow = new ProjectionCost(0, 3 * columns * sizeof(float), columns, true, 3);
        Assert.Equal(8 * MiB + 256, largeRow.Scratch(3 * 256));
        var largePlane = new ProjectionCost(0, 12 * MiB, 1024, true, 3072);
        Assert.Equal(6 * MiB + 4096, largePlane.Scratch(3072 * 6 * MiB));
        Assert.Equal(12 * MiB, largePlane.Scratch(3072 * 20 * MiB));
        var singleGroup = new ProjectionCost(0, 4 * MiB, 1024, true, 1024);
        Assert.Equal(4 * MiB, singleGroup.Scratch(10_240 * MiB));
    }

    [Fact]
    public void NinetyGiBFilterPlansFromMetadataOnlyAndStillRequiresLocalDisk()
    {
        const long GiB = 1024 * MiB;
        var kernel = Weight("resnet.encoder.stages.0.layers.0.layer.1.convolution", 131072, 40960, 3, 3);
        Assert.Equal(90 * GiB, kernel.Length);
        var network = new PipelineNetwork(PipelineFamily.Residual, 1, 1, 1, 1, 1);
        var layout = network.Measure([kernel], 0);
        var tile = FilterTile.Select(131072, 40960 * 9, GiB / 131072 / sizeof(float));
        Assert.Equal(2, tile.Channels);
        var device = new PipelineDevice(Guid.NewGuid(), 30 * GiB, kernel.Length, 1, 100, 1, false)
            { SupportsTensorSections = true };
        DeviceStage Plan(PipelineDevice pc) =>
            new DevicePlanner(layout, 0, [0, GiB, 0], [pc], 0, 0).PlanWithStreaming(0, 1, 1, 1).Single();
        var placement = Plan(device);
        Assert.True(placement.ExtendedStreaming);
        Assert.Equal(180 * GiB, placement.StreamFromBytes);
        Assert.Equal(kernel.Length, placement.Stage.DownloadBytes);
        Assert.Equal(GiB + tile.ScratchBytes, placement.Stage.MemoryBytes);
        Assert.Throws<StageCapacityException>(() => Plan(device with { DiskBytes = kernel.Length - 1 }));
    }

    [Fact]
    public void ExistingLinearStreamingKeepsAnOrdinaryMixedLeaseCompatible()
    {
        var model = new PipelineNetwork(PipelineFamily.Diffusion, 1, 1, 1, 1, 1);
        var layout = model.Measure([
            Weight("text_encoder.text_model.embeddings.position_embedding", 77, 128),
            Weight("unet.conv_in", 512, 1024, 3, 3), Weight("unet.mid_block.attn.to_q", 4096, 4096),
            Weight("vae.decoder.conv_in", 32, 4, 3, 3), Weight("vae.decoder.conv_out", 3, 32, 3, 3)
        ], 0);
        var old = new PipelineDevice(Guid.NewGuid(), 24 * MiB, 60 * MiB, 1, 100, 1, false);
        var modern = old with { Id = Guid.NewGuid(), MemoryBytes = 10 * MiB, SupportsTensorSections = true };
        DeviceStage Plan(params PipelineDevice[] pcs) =>
            new DevicePlanner(layout, 0, [0, 2 * MiB, 0], pcs, 0, 0).PlanWithStreaming(0, 3, 3, 1)[1];
        foreach (var legacy in new[] { Plan(old), Plan(old, modern) })
        {
            Assert.False(legacy.ExtendedStreaming);
            Assert.Equal(64 * MiB, legacy.StreamFromBytes);
            Assert.Equal(24 * MiB, legacy.Stage.MemoryBytes);
            Assert.Equal(old.Id, legacy.PreferredDevice);
        }
        var extended = Plan(modern);
        Assert.True(extended.ExtendedStreaming);
        Assert.Equal(18 * MiB, extended.StreamFromBytes);
        Assert.Equal(6 * MiB, extended.Stage.MemoryBytes);
    }

    [Fact]
    public void FiltersRequireModernLeasesWithBothTileAndDiskCapacity()
    {
        var model = new PipelineNetwork(PipelineFamily.Diffusion, 1, 1, 1, 1, 1);
        var kernel = Weight("unet.conv_in", 512, 1024, 3, 3);
        var layout = model.Measure([
            Weight("text_encoder.text_model.embeddings.position_embedding", 77, 128), kernel,
            Weight("vae.decoder.conv_in", 32, 4, 3, 3), Weight("vae.decoder.conv_out", 3, 32, 3, 3)
        ], 0);
        const long workspace = 2 * MiB;
        const long needed = workspace + PipelinePlanner.ConversionBufferBytes;
        var legacy = new PipelineDevice(Guid.NewGuid(), needed, kernel.Length, 1, 100, 1, false);
        var modern = legacy with { Id = Guid.NewGuid(), SupportsTensorSections = true };
        TiledPlan Plan(params PipelineDevice[] pcs) =>
            new DevicePlanner(layout, 0, [0, workspace, 0], pcs, 0, 0).PlanWithTiles(
                0, 3, 3, 1, new(1, 1, 1), _ => [0, workspace, 0]);

        var stage = Plan(legacy, modern).Stages[1];
        Assert.True(stage.ExtendedStreaming);
        Assert.Equal(modern.Id, stage.PreferredDevice);
        Assert.Equal(needed, stage.Stage.MemoryBytes);
        Assert.Equal(kernel.Length, stage.Stage.DownloadBytes);
        Assert.Equal(2 * kernel.Length, stage.StreamFromBytes);
        Assert.Throws<StageCapacityException>(() => Plan(legacy));
        Assert.Throws<StageCapacityException>(() => Plan(modern with { MemoryBytes = needed - 1 }));
        Assert.Throws<StageCapacityException>(() => Plan(modern with { DiskBytes = kernel.Length - 1 }));
        var full = Plan(legacy with { MemoryBytes = 48 * MiB }, modern).Stages[1];
        Assert.Equal(0, full.StreamFromBytes);
        Assert.False(full.ExtendedStreaming);
        Assert.Equal(legacy.Id, full.PreferredDevice);
    }
}
