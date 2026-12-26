using System.Buffers.Binary;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExtremelyWideRowsAreAddressedExactlyBeyondTheNinetiethGibibyte(bool gguf)
    {
        const long start = 90L << 30;
        const int rows = 96, width = 2_000_000_000, take = 256, first = width - 512;
        long Stride(int columns) => gguf ? GgmlBlock.For(GgmlType.Q4_K).RowBytes(columns) : columns * 2L;
        long row = Stride(width), offset = Stride(first), length = Stride(take);
        var source = new WeightSlice("test", "model", start, rows * row, gguf ? "U8" : "BF16",
            [rows, gguf ? row : width]);
        Assert.True(source.Length > 90L << 30);
        var weight = TensorWindow.Inputs(source.Dimensions, width, first, take).Select(source);
        await ReadWideColumns(weight, start + source.Length, start + offset, rows, row, length);
    }

    private async Task ReadWideColumns(WeightSlice weight, long bytes, long first, int rows, long row, long length)
    {
        TensorSource.Validate(weight, bytes);
        Assert.Equal(rows * length, weight.Length);
        Assert.Equal(rows, weight.SourceLayout!.StrideRows);
        var handler = new Handler((req, n, _) =>
        {
            long expected = first + (n - 1) * row;
            var range = req.Headers.Range!.Ranges.Single();
            Assert.Equal(expected, range.From);
            Assert.Equal(expected + length - 1, range.To);
            var data = new byte[length];
            data.AsSpan().Fill((byte)n);
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data)
            };
            response.Content.Headers.ContentRange = new(expected, expected + length - 1, bytes);
            return Task.FromResult(response);
        });
        using var hub = new HubClient(handler);
        using var reader = new HubClient.RangeReader(hub, new("https://huggingface.co/local/test"), weight.Offset,
            TensorSource.End(weight) - 1, bytes, default);
        Directory.CreateDirectory(_directory);
        await using var target = File.Create(Path.Combine(_directory, "compact"));
        var result = new byte[weight.Length];
        await new TensorTransfer(reader, weight).CopyAsync((position, data, _) =>
        {
            data.CopyTo(result.AsMemory((int)position));
            return ValueTask.CompletedTask;
        }, target, 0, default);
        Assert.Equal(rows, reader.Requests);
        Assert.Equal(result.Length, reader.BytesRead);
        for (int i = 0; i < rows; i++)
            Assert.False(result.AsSpan((int)(i * length), (int)length).ContainsAnyExcept((byte)(i + 1)));
    }

    [Theory]
    [InlineData("llama")]
    [InlineData("phi3")]
    public async Task GgufRanksKeepWholeQuantizationBlocksEvenWhenTheSourceJoinsProjections(string architecture)
    {
        var data = GgufFile(architecture, width: 64);
        var revision = new string('c', 40);
        var handler = new Handler((req, _, _) => Task.FromResult(req.RequestUri!.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal)
            ? ManifestReply(revision, data.Length) : Slice(req, data)));
        using var hub = new HubClient(handler);
        var model = await hub.ResolveAsync("local/demo", revision, default);
        Assert.Equal(new TensorAlignment(2, 1, 32), TensorAlignment.For(model.Config.Shape));
        var job = new Workload(16, 8, InferenceOnly: true, SourceWeightBytes: model.Config.SourceWeightBytes);
        var all = new StageDefinition(model.Config, job, new(0, model.Config.NumHiddenLayers));
        var source = await hub.ReadManifestAsync(model, all, default);
        var random = new Random(842);
        var values = new Dictionary<string, float[]>();
        foreach (var item in source.Weights)
        {
            var weight = item.Slice;
            if (weight.DType != "U8") continue;
            var matrix = new float[weight.Length / 18 * 32];
            data.AsSpan((int)weight.Offset, (int)weight.Length).Clear();
            for (int i = 0; i < matrix.Length / 32; i++)
                GgmlFixture.Pack(GgmlType.Q4_0, random, data.AsSpan((int)weight.Offset + i * 18, 18), matrix.AsSpan(i * 32, 32));
            values.Add(weight.Name, matrix);
        }
        using var cache = new TensorCache(_directory, Memory);
        using var prior = new TensorCache(Path.Combine(_directory, "complete"), Memory);
        var complete = await prior.ManifestAsync(hub, model, all, default);
        await prior.FetchAsync(hub, complete, Memory, default);
        for (int i = 0; i < 2; i++)
        {
            var rank = new TensorSlice(i, 2, i * 2, 2, i * 2, 2, i * 32, 32);
            Assert.Throws<InvalidDataException>(() => (rank with { Heads = 1, KeyValueHeads = 1 }).Validate(model.Config.Shape));
            Assert.Throws<InvalidDataException>(() => (rank with { Neurons = 31 }).Validate(model.Config.Shape));
            var stage = all with { Layers = all.Layers with { Slice = rank } };
            handler.Requests.Clear();
            var manifest = await cache.ManifestAsync(hub, model, stage, default);
            Assert.All(handler.Requests, r => Assert.True(r.To < model.Gguf!.DataOffset));
            handler.Requests.Clear();
            var output = Directory.CreateDirectory(Path.Combine(_directory, $"rank-{i}")).FullName;
            var transfer = await cache.StageHubAsync(hub, manifest, Memory, output, default);
            Assert.Equal(PipelinePlanner.StoredBytes(model.Config.Shape, job, stage.Layers), transfer.AssignedBytes);
            Assert.Equal(transfer.NetworkBytes, handler.Requests.Sum(r => r.To - r.From + 1));
            Assert.Equal(TensorStorage.Measure(model.Config.Shape, model.Config.SourceWeightBytes).NetworkBytes(rank),
                transfer.NetworkBytes);
            handler.Requests.Clear();
            var projected = await prior.ManifestAsync(hub, model, stage, default);
            var warm = Directory.CreateDirectory(Path.Combine(_directory, $"warm-{i}")).FullName;
            var reused = await prior.StageHubAsync(hub, projected, Memory, warm, default);
            Assert.Empty(handler.Requests);
            Assert.Equal(transfer.AssignedBytes, reused.ReusedBytes);
            Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(output, "model.safetensors")),
                await File.ReadAllBytesAsync(Path.Combine(warm, "model.safetensors")));
            var archive = new SafeTensorArchive(output);
            Assert.Equal(i == 0, archive.Contains(WeightLayout.Embedding));
            foreach (var weight in archive.Tensors.Where(t => t.DType == "U8" && t.Name != WeightLayout.Embedding))
            {
                using var reader = new GgufMatrixRows(weight, GgmlType.Q4_0);
                bool reduction = IsReduction(weight.Name);
                CheckBlock(reader, values[weight.Name], 64, reduction ? 0 : 32 * i, reduction ? 32 * i : 0);
            }
        }
    }

    [Theory]
    [InlineData(PackingOrder.Gptq, 3, 32)]
    [InlineData(PackingOrder.GptqIndexV2, 4, 17)]
    [InlineData(PackingOrder.AwqGemm, 4, 16)]
    [InlineData(PackingOrder.RowAffine, 4, 16)]
    [InlineData(PackingOrder.NvFp4, 4, 16)]
    [InlineData(PackingOrder.MxFp4, 4, 32)]
    [InlineData(PackingOrder.MxFp8, 8, 32)]
    [InlineData(PackingOrder.Int8, 8, 16)]
    [InlineData(PackingOrder.Fp8, 8, 16)]
    [InlineData(PackingOrder.FineGrainedFp8, 8, 32)]
    public async Task CompressedRanksDecodeLikeAnUnslicedArchive(PackingOrder order, int bits, int group)
    {
        var grid = order >= PackingOrder.Int8 ? new ByteScales(8, ScaleLayout.Grid) : null;
        var config = PackedConfig(order, bits, group, grid);
        var fixture = RankFixture.From(config);
        FillScales(fixture, group);
        var shapes = WeightLayout.ForStage(config.Shape, new(0, 1), false).ToDictionary(t => t.Name);
        var full = Directory.CreateDirectory(Path.Combine(_directory, "full")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(full, "model.safetensors"), fixture.File);
        var source = new SafeTensorArchive(full);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File))));
        for (int i = 0; i < 2; i++)
        {
            int keys = config.Shape.KeyValueHeads / 2;
            var range = new LayerRange(0, 1) { Slice = new(i, 2, 2 * i, 2, i * keys, keys, i * 64, 64) };
            var stage = new StageDefinition(config, new(16, 8, InferenceOnly: true), range);
            var archive = await ReadPrivateArchive(hub, fixture.Model, stage, i);
            foreach (var t in WeightLayout.ForStage(config.Shape, range, false).Where(t => t.Packing != null))
            {
                using var original = Open(shapes[t.Name], source);
                using var reader = Open(t, archive);
                var expected = new float[original.Rows * original.Columns];
                original.ReadRows(0, original.Rows, expected, default);
                bool rows = IsReduction(t.Name) == original.Transposed;
                Assert.Equal(rows ? original.Rows / 2 : original.Rows, reader.Rows);
                Assert.Equal(rows ? original.Columns : original.Columns / 2, reader.Columns);
                CheckBlock(reader, expected, original.Columns, rows ? reader.Rows * i : 0, rows ? 0 : reader.Columns * i);
            }
        }

        static IMatrixRows Open(TensorShape t, IWeights weights) => t.Packing!.Value.Channels
            ? new ChannelMatrixRows(t, weights) : new BlockMatrixReader(BlockMatrix.Grouped(t, weights));
    }

    [Fact]
    public async Task GatedProjectionAndCompanionScalesFollowTheirAssignedAxes()
    {
        const ProjectionStorage mx = ProjectionStorage.MxFp8;
        const ProjectionStorage nv = ProjectionStorage.NvFp4WithVectorInput;
        var storage = new GatedStorage(ProjectionStorage.Half, ProjectionStorage.NvFp4ScalarWithVectorInput,
            [new(mx, nv, ProjectionStorage.Float, nv, mx, nv, mx, nv),
                new(nv, mx, nv, mx, nv, ProjectionStorage.BFloat, nv, mx)], "F32");
        var text = new GatedTextGeometry(2, 64, 128, 4, 2, 16, 48, 128, 32,
            ["full_attention", "sliding_attention"], [10000, 20000], 1e-5, 1e-5, 1, 1, 1,
            "silu", false, false, 1, null);
        var config = new DecoderConfig
        {
            ModelType = GatedDecoderGeometry.Implementation, NumHiddenLayers = text.NumHiddenLayers,
            HiddenSize = text.HiddenSize, IntermediateSize = text.IntermediateSize, NumAttentionHeads = text.NumAttentionHeads,
            NumKeyValueHeads = text.NumKeyValueHeads, VocabSize = text.VocabSize, MaxPositionEmbeddings = text.MaxPositionEmbeddings,
            LayerTypes = text.LayerTypes, SlidingWindow = text.SlidingWindow, RmsNormEps = text.RmsNormEps,
            Gated = text, ProjectionStorage = storage
        };
        var fixture = RankFixture.From(config);
        FillScales(fixture, 16);
        config = DecoderConfig.FromGated(text, fixture.Weights);
        Assert.Equal(storage, config.ProjectionStorage);
        Assert.Equal(new TensorAlignment(2, 1, 32), TensorAlignment.For(config.Shape));
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File))));
        var full = Directory.CreateDirectory(Path.Combine(_directory, "full")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(full, "model.safetensors"), fixture.File);
        var original = new BlockMatrixIndex(new SafeTensorArchive(full).Tensors);
        for (int i = 0; i < 2; i++)
        {
            var rank = new TensorSlice(i, 2, 2 * i, 2, i, 1, i * 64, 64) { FirstToken = i * 24, TokenCount = 24 };
            var stage = new StageDefinition(config, new(16, 8, InferenceOnly: true), new(0, 2) { Slice = rank });
            var archive = await ReadPrivateArchive(hub, fixture.Model with { Config = config }, stage, i);
            var local = new BlockMatrixIndex(archive.Tensors);
            string key = GatedDecoderGeometry.Language + "layers.0.self_attn.gate_proj.";
            Assert.Equal([32L, 32L], archive.Resolve(key + "weight").Dimensions);
            Assert.Equal([32L, 4L], archive.Resolve(key + "weight_scale").Dimensions);
            Assert.Equal([1L], archive.Resolve(key + "weight_scale_2").Dimensions);
            Assert.Equal([1L], archive.Resolve(key + "input_scale").Dimensions);
            foreach (var t in archive.Tensors.Where(BlockMatrix.IsCompressed))
            {
                using var reader = new BlockMatrixReader(local.For(t.Name)!);
                using var source = new BlockMatrixReader(original.For(t.Name)!);
                Assert.Equal(source.ActivationScale, reader.ActivationScale);
                var values = new float[source.Rows * source.Columns];
                source.ReadRows(0, source.Rows, values, default);
                bool reduction = IsReduction(t.Name);
                Assert.Equal(reduction ? source.Rows : source.Rows / 2, reader.Rows);
                Assert.Equal(reduction ? source.Columns / 2 : source.Columns, reader.Columns);
                CheckBlock(reader, values, source.Columns, reduction ? 0 : reader.Rows * i, reduction ? reader.Columns * i : 0);
            }
        }
    }

    [Fact]
    public async Task PackedVocabularyPreservesOriginalActivationOrderAndRejectsFractionalWords()
    {
        var config = PackedConfig(PackingOrder.GptqIndexV2, 4, 17, null, packHead: true);
        Assert.Equal(8, TensorAlignment.For(config.Shape)!.Value.Tokens);
        var fixture = RankFixture.From(config);
        FillScales(fixture, 17);
        var full = Directory.CreateDirectory(Path.Combine(_directory, "full")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(full, "model.safetensors"), fixture.File);
        var source = new SafeTensorArchive(full);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File))));
        const string head = "lm_head.qweight";
        var entire = WeightLayout.ForStage(config.Shape, new(0, 1), false).Single(t => t.Name == head);
        using var original = new ChannelMatrixRows(entire, source);
        var values = new float[original.Rows * original.Columns];
        original.ReadRows(0, original.Rows, values, default);
        for (int i = 0; i < 2; i++)
        {
            var slice = new TensorSlice(i, 2, i * 2, 2, i, 1, i * 64, 64) { FirstToken = i * 24, TokenCount = 24 };
            if (i == 0) Assert.Throws<InvalidDataException>(() => (slice with { TokenCount = 23 }).Validate(config.Shape));
            var range = new LayerRange(0, 1) { Slice = slice };
            var stage = new StageDefinition(config, new(16, 8, InferenceOnly: true), range);
            var archive = await ReadPrivateArchive(hub, fixture.Model, stage, i);
            var subset = WeightLayout.ForStage(config.Shape, range, false).Single(t => t.Name == head);
            using var reader = new ChannelMatrixRows(subset, archive);
            Assert.Equal(24, reader.Columns);
            Assert.Equal([64L], archive.Resolve("lm_head.g_idx").Dimensions);
            CheckBlock(reader, values, original.Columns, 0, i * 24);
        }
    }

    [Fact]
    public void TokenWideCalibrationCannotBeRecomputedOverPartialInputs()
    {
        var grid = new ByteScales(8, ScaleLayout.Grid, new(ActivationPrecision.Int8));
        var config = PackedConfig(PackingOrder.Int8, 8, 16, grid);
        Assert.False(TensorSlice.Supports(config.Shape));
        var split = grid with { Input = new(ActivationPrecision.Int8, 32) };
        var calibrated = PackedConfig(PackingOrder.Int8, 8, 16, split);
        Assert.Equal(new TensorAlignment(2, 1, 32), TensorAlignment.For(calibrated.Shape));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(32)]
    [InlineData(32, true)]
    public async Task LatentRanksKeepTheSharedLatentsAndSliceEachExpandedHeadWidth(int queryRank, bool indexed = false)
    {
        const string root = "model.language_model.";
        const string prefix = root + "layers.0.self_attn.";
        var config = PackedConfig(PackingOrder.FineGrainedFp8, 8, 32, new(8, ScaleLayout.Grid), model: new()
        {
            ModelType = LatentAttentionGeometry.Implementation, NumHiddenLayers = 1, HiddenSize = 64,
            IntermediateSize = 128, NumAttentionHeads = 4, NumKeyValueHeads = 4, HeadDim = 24, AttentionBias = true,
            MaxPositionEmbeddings = 128, VocabSize = 48, Tower = new(root, root + WeightLayout.Output),
            Latent = new(queryRank, 32, 16, 8, 16, true, indexed ? new(8, 16, 1, 4) : null, indexed ? "i" : "f", true, null)
        });
        Assert.Equal(new TensorAlignment(2, 1, 32), TensorAlignment.For(config.Shape));
        var fixture = RankFixture.From(config);
        FillScales(fixture, 32);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File))));
        for (int i = 0; i < 3; i++)
        {
            int heads = i == 2 ? 0 : 2;
            var slice = new TensorSlice(i, 3, i * 2, heads, i * 2, heads, i * 32, i == 2 ? 64 : 32)
                { FirstToken = i * 16, TokenCount = 16 };
            var stage = new StageDefinition(config, new(16, 8, InferenceOnly: true), new(0, 1) { Slice = slice });
            var archive = await ReadPrivateArchive(hub, fixture.Model, stage, i);
            Assert.Equal([16L, 64L], archive.Resolve(config.Shape.HeadName).Dimensions);
            if (indexed) AssertIndexerPlacement(fixture, archive, i);
            Assert.Equal(i == 0, archive.Contains(prefix + "o_proj.bias"));
            if (heads == 0)
            {
                Assert.DoesNotContain(archive.Tensors, t => t.Name.StartsWith(prefix, StringComparison.Ordinal));
                continue;
            }
            if (queryRank != 0)
            {
                Assert.Equal([32L, 64L], archive.Resolve(prefix + "q_a_proj.weight").Dimensions);
                Assert.Equal([32L], archive.Resolve(prefix + "q_a_layernorm.weight").Dimensions);
            }
            string query = queryRank == 0 ? "q_proj." : "q_b_proj.";
            Assert.Equal([48L, queryRank == 0 ? 64L : 32L], archive.Resolve(prefix + query + "weight").Dimensions);
            Assert.Equal([40L, 64L], archive.Resolve(prefix + "kv_a_proj_with_mqa.weight").Dimensions);
            Assert.Equal([32L], archive.Resolve(prefix + "kv_a_layernorm.weight").Dimensions);
            Assert.Equal([64L, 32L], archive.Resolve(prefix + "kv_b_proj.weight").Dimensions);
            Assert.Equal([64L, 32L], archive.Resolve(prefix + "o_proj.weight").Dimensions);
            Assert.Equal([8L, 1L], archive.Resolve(prefix + "o_proj.weight_scale_inv").Dimensions);
            foreach (var t in archive.Tensors.Where(t => t.Name.StartsWith(prefix, StringComparison.Ordinal)))
            {
                var source = fixture.Weights.Single(w => w.Name == t.Name);
                var physical = await File.ReadAllBytesAsync(t.File);
                int stripes = t.Name.Contains(".o_proj.", StringComparison.Ordinal) ? (int)t.Dimensions[0] : 1;
                int count = (int)t.Length / stripes;
                for (int r = 0; r < stripes; r++)
                {
                    int from = (int)source.Offset + r * (int)source.Length / stripes + (source.Length == t.Length ? 0 : i * count);
                    Assert.Equal(fixture.File.AsSpan(from, count).ToArray(),
                        physical.AsSpan((int)t.Offset + r * count, count).ToArray());
                }
            }
        }
    }

    private static void AssertIndexerPlacement(RankFixture fixture, SafeTensorArchive archive, int rank)
    {
        var index = fixture.Weights.Where(t => t.Name.Contains(".self_attn.indexer.", StringComparison.Ordinal)).ToArray();
        Assert.Contains(index, t => t.Name.EndsWith(".weight_scale_inv", StringComparison.Ordinal));
        foreach (var t in index)
        {
            Assert.Equal(rank == 0, archive.Contains(t.Name));
            if (rank == 0) Assert.Equal(t.Dimensions, archive.Resolve(t.Name).Dimensions);
        }
    }

    private static DecoderConfig PackedConfig(PackingOrder order, int bits, int group, ByteScales? grid,
        bool packHead = false, DecoderConfig? model = null)
    {
        var config = model ?? new DecoderConfig
        {
            ModelType = "llama", NumHiddenLayers = 1, HiddenSize = 64, IntermediateSize = 128,
            NumAttentionHeads = 4, NumKeyValueHeads = bits == 3 ? 4 : 2, MaxPositionEmbeddings = 128, VocabSize = 48
        };
        var shape = config.Shape;
        var logical = WeightLayout.ForStage(shape, new(0, shape.Layers), false).ToArray();
        int n = logical.Length;
        var packing = new PackingTable(new byte[n], new int[n])
        {
            Orders = new byte[n], Profiles = grid == null ? null : [grid]
        };
        var types = logical.Select(t => (byte)(t.StorageType == "I64" ? GgmlType.I64 : GgmlType.F32)).ToArray();
        for (int i = 0; i < n; i++)
        {
            if (logical[i].Dimensions.Length != 2 || !(packHead && logical[i].Name == shape.HeadName) &&
                !logical[i].Name.StartsWith(shape.LayerPrefix, StringComparison.Ordinal))
                continue;
            packing.Bits[i] = (byte)bits;
            packing.Groups[i] = group;
            packing.Orders[i] = (byte)order;
            if (order is PackingOrder.NvFp4 or PackingOrder.MxFp4 or PackingOrder.MxFp8)
                types[i] = (byte)GgmlType.Bf16;
        }
        return config with { Storage = new(types, false, false) { Packing = packing } };
    }

    private static void FillScales(RankFixture fixture, int group)
    {
        foreach (var t in fixture.Weights)
        {
            var data = fixture.File.AsSpan((int)t.Offset, (int)t.Length);
            if (t.Name.EndsWith(".g_idx", StringComparison.Ordinal))
            {
                int n = data.Length / 4;
                for (int i = 0; i < n; i++) BinaryPrimitives.WriteInt32LittleEndian(data[(4 * i)..], (n - 1 - i) / group);
            }
            else if (t.DType == "F32")
                for (int i = 0; i < data.Length; i += 4) BinaryPrimitives.WriteSingleLittleEndian(data[i..], .125f * (1 + i % 23));
            else if (t.DType == "U8")
                for (int i = 0; i < data.Length; i++) data[i] = (byte)(113 + i % 11);
            else if (t.DType == "F8_E4M3" && t.Name.EndsWith(".weight_scale", StringComparison.Ordinal))
                for (int i = 0; i < data.Length; i++) data[i] = (byte)(3 + i % 64);
            else if (t.DType is "F8_E4M3" or "U32")
                for (int i = 0; i < data.Length; i++) data[i] &= 0xbf;
        }
    }

    private static bool IsReduction(string name) =>
        name.Contains(".o_proj.", StringComparison.Ordinal) || name.Contains(".down_proj.", StringComparison.Ordinal);

    private static void CheckBlock(IMatrixRows reader, float[] full, int width, int row, int column)
    {
        var actual = new float[reader.Rows * reader.Columns];
        reader.ReadRows(0, reader.Rows, actual, default);
        for (int r = 0; r < reader.Rows; r++)
            Assert.Equal(full.AsSpan((row + r) * width + column, reader.Columns).ToArray(),
                actual.AsSpan(r * reader.Columns, reader.Columns).ToArray());
    }

    private async Task<SafeTensorArchive> ReadPrivateArchive(HubClient hub, HubRevision model, StageDefinition stage, int rank)
    {
        long bytes = PipelinePlanner.StoredBytes(model.Config.Shape, stage.Workload, stage.Layers);
        using var cache = new TensorCache(_directory, bytes);
        var manifest = await cache.ManifestAsync(hub, model, stage, default);
        var output = Directory.CreateDirectory(Path.Combine(_directory, $"rank-{rank}")).FullName;
        var transfer = await cache.StageHubAsync(hub, manifest, Memory, output, default);
        Assert.Equal(bytes, transfer.AssignedBytes);
        Assert.Equal(TensorStorage.Measure(model.Config.Shape, model.Config.SourceWeightBytes)
            .NetworkBytes(stage.Layers.Slice!), transfer.NetworkBytes);
        Assert.Empty(TensorCache.ProviderInventory(_directory));
        return new(output);
    }
}
