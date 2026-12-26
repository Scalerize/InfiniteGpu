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
    [InlineData("bert")]
    [InlineData("distilbert")]
    [InlineData("mpnet")]
    [InlineData("vit")]
    [InlineData("beit")]
    [InlineData("vivit")]
    [InlineData("videomae")]
    [InlineData("timesformer")]
    [InlineData("dinov2")]
    [InlineData("axial")]
    [InlineData("depth")]
    [InlineData("packed")]
    [InlineData("bart")]
    [InlineData("whisper")]
    [InlineData("t5")]
    [InlineData("wav2vec2")]
    [InlineData("wavlm")]
    public async Task EncoderSectionPricingMatchesOnlyTheAssignedWeights(string architecture)
    {
        var (bundle, file, query, output, up, down) = EncoderFixture(architecture);
        var layout = bundle.Layout!;
        int headWidth = architecture == "t5" ? 4 : 2;
        Assert.Equal(headWidth, layout.TensorHeadWidth(1));
        Assert.Equal(0, layout.TensorUnits(0, true));
        Assert.Equal(3, layout.TensorUnits(1, true));
        Assert.Equal(11, layout.TensorUnits(1, false));
        Assert.Equal(0, layout.TensorUnits(2, false));
        var adjusted = layout.WithAllocationMargin(7);
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, file)));
        using var hub = new HubClient(handler);
        int number = 0;
        foreach (var section in new TensorSection[]
                 { new(true, 0, 1, 3), new(true, 1, 1, 3), new(true, 2, 1, 3), new(false, 0, 7, 11), new(false, 7, 4, 11) })
        {
            var range = new LayerRange(1, 1) { Section = section };
            string directory = Directory.CreateDirectory(Path.Combine(_directory, $"stage-{++number}")).FullName;
            var expected = layout.TensorBytes(1, section);
            Assert.Equal(expected with { Resident = expected.Resident + (expected.Resident * 7 + 99) / 100 },
                adjusted.TensorBytes(1, section));
            handler.Requests.Clear();
            long downloaded = await TensorCache.StagePipelineAsync(_directory, Memory, bundle, range, directory,
                ct => hub.MaterializeAsync(bundle, range, new(), directory, ct), default);
            Assert.Equal(expected.Transfer, downloaded);
            Assert.Equal(expected.Transfer, handler.Requests.Sum(r => r.To - r.From + 1));
            var archive = new SafeTensorArchive(directory);
            Assert.Equal(expected.Transfer, archive.Tensors.Sum(t => t.Length));
            Assert.Equal(expected.Resident, archive.Tensors.Sum(t => t.Dimensions.Aggregate(4L, (n, d) => n * d)));
            var input = section.Attention ? query : up;
            var reduction = section.Attention ? output : down;
            int columns = section.Count * (section.Attention ? headWidth : 1);
            int rows = !section.Attention && architecture == "packed" ? 2 * columns : columns;
            Assert.Equal([rows, 6L], archive.Resolve(input + ".weight").Dimensions);
            Assert.Equal([6L, columns], archive.Resolve(reduction + ".weight").Dimensions);
            Assert.Equal(section.Ends, archive.Contains(reduction + ".bias"));
            Assert.False(archive.Contains((section.Attention ? up : query) + ".weight"));
            if (architecture is "mpnet" or "t5")
            {
                var tables = archive.Tensors.Where(t => t.Name.EndsWith("relative_attention_bias.weight", StringComparison.Ordinal));
                if (section.Attention) Assert.Equal([16L, 1L], Assert.Single(tables).Dimensions);
                else Assert.Empty(tables);
            }
            var source = bundle.Index!.Single(w => w.Name == reduction + ".weight");
            var local = archive.Resolve(source.Name);
            byte[] written = await File.ReadAllBytesAsync(local.File);
            if (architecture is "beit" or "wavlm")
                CheckRelativeWeights(archive, section, architecture, bundle.Index!, file, written);
            if (architecture == "axial")
            {
                var name = up.Replace("up_proj", "gate_proj", StringComparison.Ordinal) + ".weight";
                Assert.Equal(!section.Attention, archive.Contains(name));
                if (!section.Attention) Assert.Equal([columns, 6L], archive.Resolve(name).Dimensions);
            }
            if (architecture == "packed" && !section.Attention)
                foreach (string key in new[] { up + ".weight", up + ".bias" })
                {
                    var original = bundle.Index!.Single(w => w.Name == key);
                    var projected = archive.Resolve(key);
                    int rowBytes = checked((int)original.Length / (2 * section.Total));
                    for (int band = 0; band < 2; ++band)
                        Assert.Equal(file.AsSpan((int)original.Offset + (band * section.Total + section.First) * rowBytes,
                            section.Count * rowBytes).ToArray(), written.AsSpan((int)projected.Offset +
                            band * section.Count * rowBytes, section.Count * rowBytes).ToArray());
                }
            for (int row = 0; row < 6; row++)
            {
                int scale = section.Attention ? headWidth : 1;
                int first = (int)source.Offset + (row * section.Total + section.First) * scale * 2;
                Assert.Equal(file.AsSpan(first, columns * 2).ToArray(),
                    written.AsSpan((int)local.Offset + row * columns * 2, columns * 2).ToArray());
            }
            string restored = Directory.CreateDirectory(Path.Combine(_directory, $"warm-{number}")).FullName;
            Assert.Equal(0, await TensorCache.StagePipelineAsync(_directory, Memory, bundle, range, restored,
                _ => throw new InvalidOperationException("The section should be cached."), default));
            Assert.Equal(written, await File.ReadAllBytesAsync(Path.Combine(restored, "model.safetensors")));
        }
    }

    private static void CheckRelativeWeights(SafeTensorArchive archive, TensorSection section, string architecture,
        WeightSlice[] index, byte[] original, byte[] written)
    {
        foreach (var source in index)
        {
            string key = source.Name;
            bool table = key.EndsWith("relative_position_bias_table", StringComparison.Ordinal) ||
                key.EndsWith("rel_attn_embed.weight", StringComparison.Ordinal);
            bool gate = key.EndsWith("gru_rel_pos_const", StringComparison.Ordinal);
            bool lambda = key.EndsWith(".lambda_2", StringComparison.Ordinal);
            if (!table && !gate && !lambda && !key.EndsWith(".lambda_1", StringComparison.Ordinal) &&
                !key.EndsWith("relative_position_index", StringComparison.Ordinal) &&
                !key.Contains("gru_rel_pos_linear", StringComparison.Ordinal)) continue;
            bool included = section.Attention != lambda;
            Assert.Equal(included, archive.Contains(key));
            if (!included) continue;
            var local = archive.Resolve(key);
            if (table || gate)
            {
                var shape = gate ? new long[] { 1, section.Count, 1, 1 } :
                    [architecture == "beit" ? 12 : 16, section.Count];
                Assert.Equal(shape, local.Dimensions);
                for (int row = 0; row < shape[0]; row++)
                    Assert.Equal(original.AsSpan((int)source.Offset + (row * section.Total + section.First) * 2, section.Count * 2).ToArray(),
                        written.AsSpan((int)local.Offset + row * section.Count * 2, section.Count * 2).ToArray());
            }
            else
            {
                Assert.Equal(source.Dimensions, local.Dimensions);
                Assert.Equal(original.AsSpan((int)source.Offset, (int)source.Length).ToArray(),
                    written.AsSpan((int)local.Offset, (int)local.Length).ToArray());
            }
        }
    }

    [Fact]
    public void EncoderSectionsRequireIndependentHeadsAndContiguousPositionGates()
    {
        var (clip, _, _, _, _, _) = EncoderFixture("timesformer");
        var video = clip.Network!.PatchVideo!;
        foreach (var unsupported in new[] { video with { Attention = PatchVideoAttention.Divided },
                     video with { Attention = PatchVideoAttention.Spatial }, video with { Grid = new(0, 0, 0) } })
            Assert.Equal(0, (clip.Network with { PatchVideo = unsupported }).Measure(clip.Index!, 0).TensorUnits(1, true));

        var (wave, _, _, _, _, _) = EncoderFixture("wavlm");
        var malformed = wave.Index!.Select(t => t.Name.EndsWith("gru_rel_pos_const", StringComparison.Ordinal)
            ? t with { Dimensions = [1, 1, 3, 1] } : t).ToArray();
        Assert.Equal(0, wave.Network!.Measure(malformed, 0).TensorUnits(1, true));

        var (depth, _, _, _, _, _) = EncoderFixture("depth");
        var implicitGrid = depth.Network! with { Depth = depth.Network!.Depth! with { Backbone = null } };
        Assert.Equal(0, implicitGrid.Measure(depth.Index!, 0).TensorUnits(1, true));
    }

    [Theory]
    [InlineData("""{"video_size":[4,4,4]}""", true)]
    [InlineData("""{"video_size":[4,4,4],"num_frames":6}""", false)]
    [InlineData("""{"video_size":[4,4,4],"image_size":8}""", false)]
    [InlineData("""{"video_size":[4,4,6]}""", false)]
    [InlineData("""{"video_size":[8,4,4]}""", false)]
    public void TubeletClipSizeMustMatchTheSectionedEncoderAndItsPositionTable(string dimensions, bool valid)
    {
        var (clip, _, _, _, _, _) = EncoderFixture("vivit");
        var config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(dimensions)!;
        config["num_attention_heads"] = JsonSerializer.SerializeToElement(3);
        config["model_type"] = JsonSerializer.SerializeToElement("vivit");
        config["tubelet_size"] = JsonSerializer.SerializeToElement(new[] { 2, 2, 2 });
        var settings = JsonSerializer.SerializeToElement(config);
        var weights = clip.Index!.ToList();
        long offset = weights[^1].Offset + weights[^1].Length;
        Add("embeddings.patch_embeddings.projection.weight", 6, 3, 2, 2, 2);
        Add("embeddings.cls_token", 1, 1, 6);
        Add("embeddings.position_embeddings", 1, 9, 6);
        Add("encoder.layer.0.layernorm_before.weight", 6);
        Add("encoder.layer.0.layernorm_after.weight", 6);
        Add("layernorm.weight", 6);
        if (!valid)
        {
            Assert.Throws<NotSupportedException>(() => TensorSchema.Bind(settings, weights));
            return;
        }
        var binding = TensorSchema.Bind(settings, weights);
        var network = binding.Network;
        Assert.Equal(9, network.PatchVideo!.Tokens);
        Assert.Equal(3, network.Measure(weights, 0).TensorUnits(1, true));
        using var normalized = JsonDocument.Parse(binding.ResolvedConfig!);
        Assert.Equal(4, normalized.RootElement.GetProperty("num_frames").GetInt32());
        Assert.Equal(4, normalized.RootElement.GetProperty("image_size").GetInt32());

        void Add(string name, params long[] axes)
        {
            long length = axes.Aggregate(2L, (n, v) => n * v);
            weights.Add(new("vivit." + name, "model.safetensors", offset, length, "F16", axes));
            offset += length;
        }
    }

    [Fact]
    public async Task PackedEncoderSectionsReopenWithTheOriginalQuantizationSettings()
    {
        var format = new GroupedPacking(8, 32, "F32", PackingOrder.FineGrainedFp8)
        {
            Scales = new(8, ScaleLayout.Grid, new(ActivationPrecision.E4M3, 32))
        };
        var config = JsonSerializer.SerializeToElement(new
        {
            quantization_config = new { quant_method = "fp8", weight_block_size = new[] { 8, 32 }, activation_scheme = "dynamic" }
        });
        var network = new PipelineNetwork(PipelineFamily.Encoder, 1, 64, 128, 4, 64) { PackedRows = new(format, null) };
        const string prefix = "bert.encoder.layer.0.";
        var entries = new List<WeightSlice>();
        long offset = 256;
        foreach (string key in new[] { "attention.self.query", "attention.self.key", "attention.self.value",
                     "attention.output.dense", "intermediate.dense", "output.dense" })
        {
            int rows = key == "intermediate.dense" ? 128 : 64;
            int columns = key == "output.dense" ? 128 : 64;
            var matrix = format.Physical(new(prefix + key + ".weight", [rows, columns]));
            Add(matrix);
            foreach (var t in format.Parameters(matrix)) Add(t);
        }
        var layout = network.Measure(entries, 0);
        Assert.Equal(2, layout.TensorStep(1, true));
        Assert.Equal(32, layout.TensorStep(1, false));
        var file = new byte[offset];
        var bundle = new PipelineBundle("offline/section", new string('c', 40), "feature-extraction", "bert", "",
            [new("model.safetensors", "model.safetensors", offset, null)])
        {
            Network = network, Layout = layout, Index = entries.ToArray()
        };
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, file))));
        foreach (bool attention in new[] { true, false })
        {
            int step = layout.TensorStep(1, attention), units = layout.TensorUnits(1, attention);
            var section = new TensorSection(attention, step, step, units);
            var range = new LayerRange(1, 1) { Section = section };
            string directory = Directory.CreateDirectory(Path.Combine(_directory, attention ? "attn" : "ffn")).FullName;
            long downloaded = await hub.MaterializeAsync(bundle, range, new(), directory, default);
            Assert.Equal(layout.TensorBytes(1, section).Transfer, downloaded);
            var archive = new SafeTensorArchive(directory);
            var matrices = new BlockMatrixIndex(archive.Tensors, config);
            string name = prefix + (attention ? "attention.output.dense.weight" : "output.dense.weight");
            var output = matrices.For(name)!;
            Assert.Equal(32, output.Columns);
            Assert.Equal([8L, 1L], output.Scales.Dimensions);
            Assert.Equal([4L, 2L], matrices.For(prefix + (attention ? "attention.self.query.weight" :
                "intermediate.dense.weight"))!.Scales.Dimensions);
        }

        void Add(TensorShape t)
        {
            long size = t.StorageBytes(4);
            entries.Add(new(t.Name, "model.safetensors", offset, size, t.StorageType!, t.Dimensions));
            offset += size;
        }
    }

    [Fact]
    public async Task QuantizedEncoderSectionsHonorWholeGgmlBlocksAndReserveTheReaderTile()
    {
        var file = GgufFile("bert", width: 64);
        string revision = new('c', 40);
        var handler = new Handler((req, _, _) => Task.FromResult(req.RequestUri!.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal)
            ? ManifestReply(revision, file.Length) : Slice(req, file)));
        using var hub = new HubClient(handler);
        var model = await hub.InspectAsync("local/demo", revision, default);
        var layout = model.Layout!;
        Assert.Equal(4, layout.TensorUnits(1, true));
        Assert.Equal(16, layout.TensorHeadWidth(1));
        Assert.Equal(2, layout.TensorStep(1, true));
        Assert.Equal(32, layout.TensorStep(1, false));
        handler.Requests.Clear();
        var invalid = new LayerRange(1, 1) { Section = new(true, 1, 2, 4) };
        await Assert.ThrowsAsync<InvalidDataException>(() => hub.MaterializeAsync(model, invalid, new(), _directory, default));
        Assert.Empty(handler.Requests);
        foreach (bool attention in new[] { true, false })
        {
            int step = layout.TensorStep(1, attention);
            var section = new TensorSection(attention, step, step, 2 * step);
            var range = new LayerRange(1, 1) { Section = section };
            string directory = Directory.CreateDirectory(Path.Combine(_directory, attention ? "attn" : "ffn")).FullName;
            var price = layout.TensorBytes(1, section);
            await hub.MaterializeAsync(model, range, new(), directory, default);
            var archive = new SafeTensorArchive(directory);
            Assert.Equal(archive.Tensors.Sum(t => t.Length), price.Transfer);
            Assert.Equal(3L * PipelinePlanner.ConversionBufferBytes + archive.Tensors.Where(t => t.Ggml == null).Sum(t => t.Length),
                price.Resident);
            string name = attention ? "encoder.layer.0.attention.output.dense.weight" : "encoder.layer.0.output.dense.weight";
            var output = archive.Resolve(name);
            Assert.Equal(GgmlType.Q4_0, output.Ggml);
            Assert.Equal([64L, 32L], GgmlRows.Logical(output).Dimensions);
            var original = model.Index!.Single(w => w.Name == name);
            var compact = await File.ReadAllBytesAsync(output.File);
            for (int i = 0; i < 64; i++)
                Assert.Equal(file.AsSpan((int)original.Offset + 36 * i + 18, 18).ToArray(),
                    compact.AsSpan((int)output.Offset + 18 * i, 18).ToArray());
        }
    }

    [Fact]
    public async Task ParameterlessEncoderPoolingIsAValidTerminalStage()
    {
        var (bundle, _, _, _, _, _) = EncoderFixture("bert");
        var handler = new Handler((_, _, _) => throw new InvalidOperationException("Unexpected weight transfer."));
        using var hub = new HubClient(handler);
        var terminal = new LayerRange(2, 1);
        Directory.CreateDirectory(_directory);
        Assert.Equal(0, await hub.MaterializeAsync(bundle, terminal, new(), _directory, default));
        Assert.Empty(new SafeTensorArchive(_directory).Tensors);
        var pair = bundle with { Network = bundle.Network! with { TextEncoder = new(0, true, TextPositionBias.None) } };
        await Assert.ThrowsAsync<InvalidDataException>(() => hub.MaterializeAsync(pair, terminal, new(), _directory, default));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task MissingProjectionOrWrongSectionBudgetDoesNotReadWeights()
    {
        var (bundle, _, query, _, _, _) = EncoderFixture("bert");
        var incomplete = bundle.Index!.Where(t => t.Name != query + ".weight").ToArray();
        var layout = bundle.Network!.Measure(incomplete, 0);
        Assert.Equal(0, layout.TensorUnits(1, true));
        Assert.Equal(0, layout.TensorUnits(1, false));
        Assert.Equal(0, layout.TensorHeadWidth(1));
        var handler = new Handler((_, _, _) => throw new InvalidOperationException("Invalid section contacted model hub."));
        using var hub = new HubClient(handler);
        var bad = new LayerRange(1, 1) { Section = new(true, 0, 2, 4) };
        await Assert.ThrowsAsync<InvalidDataException>(() => hub.MaterializeAsync(bundle, bad, new(), _directory, default));
        var section = new LayerRange(1, 1) { Section = new(false, 0, 1, 11) };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            hub.MaterializeAsync(bundle with { Index = incomplete, Layout = layout }, section, new(), _directory, default));
        Assert.Empty(handler.Requests);
    }

    private static (PipelineBundle Bundle, byte[] File, string Query, string Output, string Up, string Down)
        EncoderFixture(string architecture)
    {
        var (family, prefix, attention, output, up, down) = architecture switch
        {
            "distilbert" => (PipelineFamily.Encoder, "distilbert.transformer.layer.0.", "attention.q_lin",
                "attention.out_lin", "ffn.lin1", "ffn.lin2"),
            "mpnet" => (PipelineFamily.Encoder, "mpnet.encoder.layer.0.", "attention.attn.q",
                "attention.attn.o", "intermediate.dense", "output.dense"),
            "vit" or "beit" or "vivit" or "videomae" or "timesformer" =>
                (PipelineFamily.Vision, architecture + ".encoder.layer.0.", "attention.attention.query",
                "attention.output.dense", "intermediate.dense", "output.dense"),
            "dinov2" => (PipelineFamily.Vision, "dinov2.encoder.layer.0.", "attention.attention.query",
                "attention.output.dense", "mlp.fc1", "mlp.fc2"),
            "axial" or "depth" => (PipelineFamily.Vision, "backbone.layer.0.", "attention.q_proj",
                "attention.o_proj", "mlp.up_proj", "mlp.down_proj"),
            "packed" => (PipelineFamily.Vision, "backbone.layer.0.", "attention.attention.query",
                "attention.output.dense", "mlp.weights_in", "mlp.weights_out"),
            "bart" or "whisper" => (architecture == "whisper" ? PipelineFamily.SpeechEncoder : PipelineFamily.Sequence,
                "model.encoder.layers.0.", "self_attn.q_proj", "self_attn.out_proj", "fc1", "fc2"),
            "t5" => (PipelineFamily.Sequence, "encoder.block.0.", "layer.0.SelfAttention.q",
                "layer.0.SelfAttention.o", "layer.1.DenseReluDense.wi_0", "layer.1.DenseReluDense.wo"),
            "wav2vec2" or "wavlm" => (PipelineFamily.AudioFeatures, architecture + ".encoder.layers.0.", "attention.q_proj",
                "attention.out_proj", "feed_forward.intermediate_dense", "feed_forward.output_dense"),
            _ => (PipelineFamily.Encoder, "bert.encoder.layer.0.", "attention.self.query",
                "attention.output.dense", "intermediate.dense", "output.dense")
        };
        var network = new PipelineNetwork(family, 1, 6, 11, 3, 32);
        if (architecture == "wav2vec2")
            network = network with { Waveform = new("wav2vec2.", false, false, 0, 0, 0, 0, 0) };
        if (architecture == "wavlm")
            network = network with { Waveform = new("wavlm.", false, false, 16, 128, 0, 0, 0) };
        if (architecture == "beit")
            network = network with { PatchImage = new("beit.", 4, 2, 6, 11, 1, 3, 0, false, true, true) };
        if (architecture is "axial" or "depth" or "packed")
        {
            var mode = architecture switch
            {
                "packed" => ImageFeedForward.Packed, "axial" => ImageFeedForward.Gated, _ => ImageFeedForward.UpDown
            };
            var grid = new AxialImageGeometry("backbone.", "backbone.layer.", 4, 4, 2, 2, 6, 11, 3, 1, 0, 10000,
                mode, true, false, false, false, [1], architecture == "packed", new(2, 2, false), null);
            grid.Validate();
            network = architecture == "depth" ? network with { Depth = new(2, 1, 6, 6) { Backbone = grid } } :
                network with { AxialImage = grid, Layers = grid.Blocks - 2 };
        }
        if (architecture is "timesformer" or "vivit" or "videomae")
        {
            bool frames = architecture == "timesformer";
            bool sine = architecture == "videomae";
            network = network with
            {
                PatchVideo = new(architecture + ".", frames ? PatchVideoAttention.Joint : PatchVideoAttention.Tubelets,
                    4, 4, frames ? 1 : 2, 2, 2, 6, 11, 3, 1, 0, sine) { NoOutputNorm = sine }
            };
        }
        long offset = 256;
        var tensors = new List<WeightSlice>();
        int width = architecture == "t5" ? 12 : 6;
        if (architecture is "vit" or "timesformer") Add(prefix + "attention.attention.qkv.weight", width * 3, 6);
        else
        {
            Add(prefix + attention + ".weight", width, 6);
            Add(prefix + attention.Replace("query", "key", StringComparison.Ordinal).Replace(".q", ".k", StringComparison.Ordinal) + ".weight", width, 6);
            Add(prefix + attention.Replace("query", "value", StringComparison.Ordinal).Replace(".q", ".v", StringComparison.Ordinal) + ".weight", width, 6);
        }
        Add(prefix + output + ".weight", 6, width);
        Add(prefix + output + ".bias", 6);
        int expansion = architecture == "packed" ? 22 : 11;
        Add(prefix + up + ".weight", expansion, 6);
        Add(prefix + up + ".bias", expansion);
        if (architecture == "axial") Add(prefix + "mlp.gate_proj.weight", expansion, 6);
        Add(prefix + down + ".weight", 6, 11);
        Add(prefix + down + ".bias", 6);
        Add(prefix + "layer_norm.weight", 6);
        if (architecture == "mpnet") Add("mpnet.encoder.relative_attention_bias.weight", 16, 3);
        if (architecture == "videomae")
        {
            Add(prefix + "attention.attention.q_bias", width);
            Add(prefix + "attention.attention.v_bias", width);
        }
        if (architecture == "wavlm")
        {
            Add(prefix + "attention.rel_attn_embed.weight", 16, 3);
            Add(prefix + "attention.gru_rel_pos_const", 1, 3, 1, 1);
            Add(prefix + "attention.gru_rel_pos_linear.weight", 8, 2);
            Add(prefix + "attention.gru_rel_pos_linear.bias", 8);
        }
        if (architecture == "beit")
        {
            const string shared = "beit.encoder.relative_position_bias.";
            string local = prefix + "attention.attention.relative_position_bias.";
            Add(shared + "relative_position_bias_table", 12, 3);
            Add(local + "relative_position_bias_table", 12, 3);
            Encoded(shared + "relative_position_index", "I64", 8, [5, 5]);
            Encoded(local + "relative_position_index", "I32", 4, [25]);
            Add(prefix + "lambda_1", 6);
            Add(prefix + "lambda_2", 6);
        }
        if (architecture == "t5")
        {
            Add(prefix + "layer.1.DenseReluDense.wi_1.weight", 11, 6);
            Add(prefix + "layer.0.SelfAttention.relative_attention_bias.weight", 16, 3);
        }
        var file = new byte[offset];
        new Random(302).NextBytes(file);
        var bundle = new PipelineBundle("offline/section", new string('a', 40), "feature-extraction", architecture, "",
            [new("model.safetensors", "model.safetensors", offset, null)])
        {
            Network = network, Layout = network.Measure(tensors, 0), Index = tensors.ToArray()
        };
        return (bundle, file, prefix + attention, prefix + output, prefix + up, prefix + down);

        void Add(string name, params long[] dimensions) => Encoded(name, "F16", 2, dimensions);

        void Encoded(string name, string dtype, long size, long[] dimensions)
        {
            long length = dimensions.Aggregate(size, (bytes, axis) => bytes * axis);
            tensors.Add(new(name, "model.safetensors", offset, length, dtype, dimensions));
            offset += length;
        }
    }
}
