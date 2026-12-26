using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ClassifierSectionsKeepTheCorrectStackAndReduceEachAttentionOnce(bool relative, bool perLayer)
    {
        int decoderHeads = relative ? 4 : 3;
        var network = new PipelineNetwork(PipelineFamily.Sequence, 4, 12, 17, 4, 32, EncoderLayers: 2)
        {
            SequenceClassifier = new("model.", "classification_head.", 0, true, 12, 3)
                { RelativeWidth = relative ? 8 : 0, PerLayerBias = perLayer, Gated = relative },
            ClassifierSections = (4, 17, decoderHeads, 13)
        };
        var source = new StackWeights();
        string Prefix(bool decoder, int index) =>
            $"model.{(decoder ? "decoder" : "encoder")}.{(relative ? "block" : "layers")}.{index}.";
        string self = relative ? "layer.0.SelfAttention." : "self_attn.";
        string cross = relative ? "layer.1.EncDecAttention." : "encoder_attn.";
        string query = relative ? "q.weight" : "q_proj.weight";
        string output = relative ? "o.weight" : "out_proj.weight";
        string bias = relative ? "o.bias" : "out_proj.bias";
        string[] norms = relative ? ["layer.0.layer_norm", "layer.1.layer_norm", "layer.2.layer_norm"] :
            ["self_attn_layer_norm", "encoder_attn_layer_norm", "final_layer_norm"];
        int projected = relative ? 8 : 12;
        for (int i = 0; i < 2; ++i)
        foreach (bool decoder in new[] { false, true })
        {
            string prefix = Prefix(decoder, i);
            source.Attention(prefix + self, 12, projected, relative);
            if (decoder) source.Attention(prefix + cross, 12, projected, relative);
            if (relative && (i == 0 || perLayer)) source.Add(prefix + self + "relative_attention_bias.weight", 16, 4);
            string path = relative ? prefix + (decoder ? "layer.2." : "layer.1.") + "DenseReluDense." : prefix;
            int expansion = decoder ? 13 : 17;
            source.Add(path + (relative ? "wi_0.weight" : "fc1.weight"), expansion, 12);
            if (relative) source.Add(path + "wi_1.weight", expansion, 12);
            source.Add(path + (relative ? "wo.weight" : "fc2.weight"), 12, expansion);
            if (decoder)
                foreach (string norm in norms) source.Add(prefix + norm + ".weight", 12);
        }
        var (bundle, file) = source.Build(network);
        var layout = bundle.Layout!;
        Assert.Equal(4, layout.TensorUnits(2, true));
        Assert.Equal(17, layout.TensorUnits(2, false));
        Assert.Equal(2 * decoderHeads, layout.TensorUnits(4, true));
        Assert.Equal(13, layout.TensorUnits(4, false));
        Assert.Equal(projected / decoderHeads, layout.TensorHeadWidth(4));
        var crossing = new TensorSection(true, decoderHeads - 1, 2, 2 * decoderHeads);
        Assert.Throws<InvalidDataException>(() => layout.TensorBytes(4, crossing));
        string final = Prefix(true, 1);
        var incomplete = bundle.Index!.Where(t => t.Name != final + cross + query).ToArray();
        Assert.Equal(0, network.Measure(incomplete, 0).TensorUnits(4, true));

        var encoder = await ReadStackAsync(bundle, file, 2, new(true, 1, 1, 4));
        Assert.Equal([projected / 4L, 12L], encoder.Resolve(Prefix(false, 1) + self + query).Dimensions);
        if (relative) CheckTable(encoder, false);
        for (int operation = 0; operation < 2; ++operation)
        foreach (int head in new[] { 0, decoderHeads - 1 })
        {
            var section = new TensorSection(true, operation * decoderHeads + head, 1, 2 * decoderHeads);
            var stage = await ReadStackAsync(bundle, file, 4, section);
            string selected = final + (operation == 0 ? self : cross);
            string omitted = final + (operation == 0 ? cross : self);
            Assert.DoesNotContain(stage.Tensors, t => t.Name.StartsWith(omitted, StringComparison.Ordinal));
            int channels = projected / decoderHeads;
            Assert.Equal([channels, 12L], stage.Resolve(selected + query).Dimensions);
            Assert.Equal([12L, channels], stage.Resolve(selected + output).Dimensions);
            Assert.Equal(head + 1 == decoderHeads, stage.Contains(selected + bias));
            var original = bundle.Index!.Single(w => w.Name == selected + query);
            var sliced = stage.Resolve(selected + query);
            var data = await File.ReadAllBytesAsync(sliced.File);
            Assert.Equal(file.AsSpan((int)(original.Offset + head * sliced.Length), (int)sliced.Length).ToArray(),
                data.AsSpan((int)sliced.Offset, (int)sliced.Length).ToArray());
            CheckNorms(stage, operation);
            if (relative && operation == 0) CheckTable(stage, true);
            else Assert.DoesNotContain(stage.Tensors, t => t.Name.EndsWith("relative_attention_bias.weight", StringComparison.Ordinal));
        }
        var feed = await ReadStackAsync(bundle, file, 4, new(false, 8, 5, 13));
        CheckNorms(feed, 2);
        Assert.Equal([5L, 12L], feed.Resolve(final + (relative ? "layer.2.DenseReluDense.wi_0.weight" : "fc1.weight")).Dimensions);
        Assert.DoesNotContain(feed.Tensors, t => t.Name.Contains("attn", StringComparison.Ordinal) ||
            t.Name.Contains("Attention", StringComparison.Ordinal));

        void CheckNorms(SafeTensorArchive archive, int operation)
        {
            for (int j = 0; j < norms.Length; ++j)
                Assert.Equal(j == operation, archive.Contains(final + norms[j] + ".weight"));
        }

        void CheckTable(SafeTensorArchive archive, bool decoder)
        {
            var table = Assert.Single(archive.Tensors,
                t => t.Name.EndsWith("relative_attention_bias.weight", StringComparison.Ordinal));
            Assert.Equal(Prefix(decoder, perLayer ? 1 : 0) + self + "relative_attention_bias.weight", table.Name);
            Assert.Equal([16L, 1L], table.Dimensions);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task DualEncoderSectionsUseEachTowerAndKeepVideoMessagesWhole(bool sigmoid, bool video, bool fused)
    {
        var geometry = new ContrastiveGeometry(new(12, 17, 4, 1, sigmoid ? 4 : 5), new(8, 13, 2, 1, 32),
            4, 2, video ? 2 : 1, 12, sigmoid, video ? new(1, 4, 17, 1, 4, 17) : null);
        var network = geometry.Network();
        var source = new StackWeights();
        const string image = "vision_model.encoder.layers.0.";
        const string text = "text_model.encoder.layers.0.";
        foreach (var (prefix, tower) in new[] { (image, geometry.Vision), (text, geometry.Text) })
        {
            if (fused)
            {
                source.Add(prefix + "self_attn.qkv.weight", 3 * tower.Width, tower.Width);
                source.Add(prefix + "self_attn.qkv.bias", 3 * tower.Width);
                source.Add(prefix + "self_attn.projection.weight", tower.Width, tower.Width);
                source.Add(prefix + "self_attn.projection.bias", tower.Width);
            }
            else source.Attention(prefix + "self_attn.", tower.Width, tower.Width);
            source.Add(prefix + "mlp.fc1.weight", tower.Expansion, tower.Width);
            source.Add(prefix + "mlp.fc2.weight", tower.Width, tower.Expansion);
        }
        if (video)
        {
            source.Attention(image + "message_attn.", 12, 12);
            source.Add(image + "message_fc.weight", 12, 12);
            source.Add(image + "message_ln.weight", 12);
        }
        var (bundle, file) = source.Build(network);
        var layout = bundle.Layout!;
        Assert.Equal(0, layout.TensorUnits(geometry.Bridge, true));
        Assert.Equal(4, layout.TensorUnits(1, true));
        Assert.Equal(2, layout.TensorUnits(3, true));
        Assert.Equal(17, layout.TensorUnits(1, false));
        Assert.Equal(13, layout.TensorUnits(3, false));
        Assert.Equal(3, layout.TensorHeadWidth(1));
        Assert.Equal(4, layout.TensorHeadWidth(3));
        Assert.Equal(0, (network with { Contrastive = null }).Measure(bundle.Index!, 0).TensorUnits(1, true));
        var vision = await ReadStackAsync(bundle, file, 1, new(true, 1, 2, 4));
        string query = fused ? "self_attn.qkv.weight" : "self_attn.q_proj.weight";
        string output = fused ? "self_attn.projection" : "self_attn.out_proj";
        Assert.Equal([fused ? 18L : 6L, 12L], vision.Resolve(image + query).Dimensions);
        Assert.Equal([12L, 6L], vision.Resolve(image + output + ".weight").Dimensions);
        Assert.False(vision.Contains(image + output + ".bias"));
        if (fused)
        {
            Assert.Equal([18L], vision.Resolve(image + "self_attn.qkv.bias").Dimensions);
            foreach (string key in new[] { image + query, image + "self_attn.qkv.bias" })
            {
                var original = bundle.Index!.Single(w => w.Name == key);
                var local = vision.Resolve(key);
                var data = await File.ReadAllBytesAsync(local.File);
                int row = (int)original.Length / 36;
                for (int band = 0; band < 3; band++)
                    Assert.Equal(file.AsSpan((int)original.Offset + (12 * band + 3) * row, 6 * row).ToArray(),
                        data.AsSpan((int)local.Offset + 6 * band * row, 6 * row).ToArray());
            }
        }
        var feed = await ReadStackAsync(bundle, file, 1, new(false, 0, 7, 17));
        Assert.Equal([12L, 7L], feed.Resolve(image + "mlp.fc2.weight").Dimensions);
        if (video)
        {
            foreach (var tensor in bundle.Index!.Where(t => t.Name.Contains(".message_", StringComparison.Ordinal)))
            {
                Assert.Equal(tensor.Dimensions, vision.Resolve(tensor.Name).Dimensions);
                Assert.False(feed.Contains(tensor.Name));
            }
        }
        var language = await ReadStackAsync(bundle, file, 3, new(true, 1, 1, 2));
        Assert.Equal([fused ? 12L : 4L, 8L], language.Resolve(text + query).Dimensions);
        Assert.True(language.Contains(text + output + ".bias"));
        Assert.All(language.Tensors, t => Assert.StartsWith(text, t.Name));
    }

    [Fact]
    public async Task TransposedFusedClipSectionsKeepQkvInNativeRowOrder()
    {
        var geometry = new ContrastiveGeometry(new(8, 13, 4, 1, 5), new(8, 13, 4, 1, 32),
            4, 2, 1, 8, false) { FeaturesOnly = true };
        var network = geometry.Network();
        const string prefix = "vision_model.encoder.layers.0.";
        const string qkv = prefix + "self_attn.qkv.weight";
        var source = new StackWeights();
        source.Add(qkv, 24, 8);
        source.Add(prefix + "self_attn.projection.weight", 8, 8);
        source.Add(prefix + "mlp.fc1.weight", 13, 8);
        source.Add(prefix + "mlp.fc2.weight", 8, 13);
        var (bundle, file) = source.Build(network);
        var index = bundle.Index!.Select(t => t.Name == qkv ? t with { SourceLayout = new(true, null, -1) } : t).ToArray();
        bundle = bundle with { Index = index, Layout = network.Measure(index, 0) };
        var stage = await ReadStackAsync(bundle, file, 1, new(true, 1, 2, 4));
        var local = stage.Resolve(qkv);
        Assert.Equal([12L, 8L], local.Dimensions);
        var data = await File.ReadAllBytesAsync(local.File);
        for (int band = 0; band < 3; band++)
        for (int output = 0; output < 4; output++)
        for (int input = 0; input < 8; input++)
        {
            int physical = (int)index[0].Offset + (input * 24 + band * 8 + 2 + output) * 2;
            int compact = (int)local.Offset + ((band * 4 + output) * 8 + input) * 2;
            Assert.Equal(file.AsSpan(physical, 2).ToArray(), data.AsSpan(compact, 2).ToArray());
        }
    }

    [Fact]
    public async Task DividedVideoSectionsApplyTheTemporalProjectionOnlyAfterTheLastHead()
    {
        var geometry = new PatchVideoGeometry("timesformer.", PatchVideoAttention.Divided,
            4, 4, 1, 2, 2, 6, 11, 3, 1, 0);
        var network = new PipelineNetwork(PipelineFamily.Vision, 1, 6, 11, 3, geometry.Tokens) { PatchVideo = geometry };
        var source = new StackWeights();
        const string prefix = "timesformer.encoder.layer.0.";
        const string temporal = prefix + "temporal_attention.";
        const string spatial = prefix + "attention.";
        foreach (string attention in new[] { temporal, spatial })
        {
            source.Add(attention + "attention.qkv.weight", 18, 6);
            source.Add(attention + "attention.qkv.bias", 18);
            source.Add(attention + "output.dense.weight", 6, 6);
            source.Add(attention + "output.dense.bias", 6);
        }
        source.Add(prefix + "temporal_dense.weight", 6, 6);
        source.Add(prefix + "temporal_dense.bias", 6);
        source.Add(prefix + "temporal_layernorm.weight", 6);
        source.Add(prefix + "layernorm_before.weight", 6);
        source.Add(prefix + "layernorm_after.weight", 6);
        source.Add(prefix + "intermediate.dense.weight", 11, 6);
        source.Add(prefix + "output.dense.weight", 6, 11);
        var (bundle, file) = source.Build(network);
        var layout = bundle.Layout!;
        Assert.Equal(6, layout.TensorUnits(1, true));
        Assert.Equal(11, layout.TensorUnits(1, false));
        Assert.Throws<InvalidDataException>(() => layout.TensorBytes(1, new(true, 2, 2, 6)));
        var incomplete = bundle.Index!.Where(t => t.Name != prefix + "temporal_dense.weight").ToArray();
        Assert.Equal(0, network.Measure(incomplete, 0).TensorUnits(1, true));
        foreach (int head in new[] { 0, 2, 3, 5 })
        {
            var stage = await ReadStackAsync(bundle, file, 1, new(true, head, 1, 6));
            string selected = head < 3 ? temporal : spatial;
            string omitted = head < 3 ? spatial : temporal;
            Assert.DoesNotContain(stage.Tensors, t => t.Name.StartsWith(omitted, StringComparison.Ordinal));
            Assert.Equal([2L, 6L], stage.Resolve(selected + "attention.query.weight").Dimensions);
            Assert.Equal([2L], stage.Resolve(selected + "attention.value.bias").Dimensions);
            Assert.Equal([6L, 2L], stage.Resolve(selected + "output.dense.weight").Dimensions);
            Assert.Equal(head % 3 == 2, stage.Contains(selected + "output.dense.bias"));
            Assert.Equal(head == 2, stage.Contains(prefix + "temporal_dense.weight"));
            Assert.Equal(head == 2, stage.Contains(prefix + "temporal_dense.bias"));
            Assert.Equal(head < 3, stage.Contains(prefix + "temporal_layernorm.weight"));
            Assert.Equal(head >= 3, stage.Contains(prefix + "layernorm_before.weight"));
            Assert.False(stage.Contains(prefix + "layernorm_after.weight"));
        }
        var feed = await ReadStackAsync(bundle, file, 1, new(false, 0, 6, 11));
        Assert.True(feed.Contains(prefix + "layernorm_after.weight"));
        Assert.DoesNotContain(feed.Tensors, t => t.Name.Contains("attention.", StringComparison.Ordinal) ||
            t.Name.Contains("temporal_", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PackedTowerSectionsKeepScaleGroupsWithTheirProjection(bool decoder)
    {
        var format = new GroupedPacking(8, 32, "F32", PackingOrder.FineGrainedFp8)
        {
            Scales = new(8, ScaleLayout.Grid, new(ActivationPrecision.E4M3, 32))
        };
        var config = JsonSerializer.SerializeToElement(new
        {
            quantization_config = new { quant_method = "fp8", weight_block_size = new[] { 8, 32 }, activation_scheme = "dynamic" }
        });
        var network = decoder ? new PipelineNetwork(PipelineFamily.Sequence, 2, 64, 128, 4, 32, EncoderLayers: 1)
            { SequenceClassifier = new("model.", "classification_head.", 0, true, 64, 2) } :
            new ContrastiveGeometry(new(64, 128, 4, 1, 5), new(64, 128, 4, 1, 32), 4, 2, 2, 64, false,
                new(1, 4, 128, 1, 4, 128)).Network();
        network = network with { PackedRows = new(format, null) };
        var source = new StackWeights(format);
        string prefix = decoder ? "model.decoder.layers.0." : "vision_model.encoder.layers.0.";
        string self = prefix + "self_attn.";
        string extra = prefix + (decoder ? "encoder_attn." : "message_attn.");
        source.Attention(self, 64, 64);
        source.Attention(extra, 64, 64);
        source.Add(prefix + (decoder ? "fc1.weight" : "mlp.fc1.weight"), 128, 64);
        source.Add(prefix + (decoder ? "fc2.weight" : "mlp.fc2.weight"), 64, 128);
        var (bundle, file) = source.Build(network);
        int block = decoder ? 2 : 1;
        var layout = bundle.Layout!;
        int total = layout.TensorUnits(block, true);
        Assert.Equal(decoder ? 8 : 4, total);
        Assert.Equal(2, layout.TensorStep(block, true));
        Assert.Throws<InvalidDataException>(() => layout.TensorBytes(block, new(true, 1, 2, total)));
        var part = new TensorSection(true, total - 2, 2, total);
        // The narrow 64-row output is read in one span. The compact file
        // excludes the 32-byte gaps between consecutive selected columns.
        var stage = await ReadStackAsync(bundle, file, block, part, skipped: 63 * 32);
        long values = 4 * 64 * 32 + 64 + (decoder ? 0 : 4 * 64 * 64 + 64);
        Assert.Equal(3L * PipelinePlanner.ConversionBufferBytes + values * sizeof(float),
            layout.TensorBytes(block, part).Resident);
        var matrices = new BlockMatrixIndex(stage.Tensors, config);
        string selected = decoder ? extra : self;
        Assert.Equal([4L, 2L], matrices.For(selected + "q_proj.weight")!.Scales.Dimensions);
        Assert.Equal([8L, 1L], matrices.For(selected + "out_proj.weight")!.Scales.Dimensions);
        if (decoder) Assert.DoesNotContain(stage.Tensors, t => t.Name.StartsWith(self, StringComparison.Ordinal));
        else Assert.Equal([8L, 2L], matrices.For(extra + "out_proj.weight")!.Scales.Dimensions);
    }

    private async Task<SafeTensorArchive> ReadStackAsync(PipelineBundle bundle, byte[] file, int block,
        TensorSection section, int skipped = 0)
    {
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, file)));
        using var hub = new HubClient(handler);
        var range = new LayerRange(block, 1) { Section = section };
        string directory = Directory.CreateDirectory(Path.Combine(_directory, $"{block}-{section.Attention}-{section.First}")).FullName;
        var expected = bundle.Layout!.TensorBytes(block, section);
        long downloaded = await TensorCache.StagePipelineAsync(_directory, Memory, bundle, range, directory,
            ct => hub.MaterializeAsync(bundle, range, new(), directory, ct), default);
        var archive = new SafeTensorArchive(directory);
        Assert.Equal(expected.Transfer, downloaded);
        Assert.Equal(downloaded + skipped, handler.Requests.Sum(r => r.To - r.From + 1));
        Assert.Equal(downloaded, archive.Tensors.Sum(t => t.Length));
        if (bundle.Network!.PackedRows == null) Assert.Equal(downloaded * 2, expected.Resident);
        var warm = Directory.CreateDirectory(directory + "-cached");
        Assert.Equal(0, await TensorCache.StagePipelineAsync(_directory, Memory, bundle, range, warm.FullName,
            _ => throw new InvalidOperationException("The section should be cached."), default));
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(directory, "model.safetensors")),
            await File.ReadAllBytesAsync(Path.Combine(warm.FullName, "model.safetensors")));
        return archive;
    }

    private sealed class StackWeights(GroupedPacking? format = null)
    {
        private readonly List<WeightSlice> _tensors = [];
        private long _offset = 256;

        public void Add(string name, params long[] dims)
        {
            if (format is { } packing && dims.Length == 2)
            {
                var weight = packing.Physical(new(name, dims));
                Store(weight);
                foreach (var side in packing.Parameters(weight)) Store(side);
            }
            else Store(new(name, dims) { StorageType = "F16" });
        }

        private void Store(TensorShape t)
        {
            long length = t.StorageBytes(4);
            _tensors.Add(new(t.Name, "model.safetensors", _offset, length, t.StorageType!, t.Dimensions));
            _offset += length;
        }

        public void Attention(string path, int width, int projected, bool relative = false)
        {
            foreach (string key in new[] { "q", "k", "v" })
                Add(path + key + (relative ? ".weight" : "_proj.weight"), projected, width);
            string output = path + (relative ? "o" : "out_proj");
            Add(output + ".weight", width, projected);
            Add(output + ".bias", width);
        }

        public (PipelineBundle Bundle, byte[] File) Build(PipelineNetwork network)
        {
            var file = new byte[_offset];
            new Random(302).NextBytes(file);
            var bundle = new PipelineBundle("offline/towers", new string('b', 40), "text-classification", "bart", "",
                [new("model.safetensors", "model.safetensors", _offset, null)])
            {
                Network = network, Layout = network.Measure(_tensors, 0), Index = _tensors.ToArray()
            };
            return (bundle, file);
        }
    }
}
