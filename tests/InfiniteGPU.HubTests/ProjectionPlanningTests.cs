using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class ProjectionPlanningTests
{
    private const long MiB = 1 << 20;
    private static readonly PipelineNetwork Network = new(PipelineFamily.Encoder, 1, 1024, 4096, 8, 512);
    private static readonly PipelineLayout Layout = Network.Measure(
    [
        Matrix("embeddings.word_embeddings", 128), Matrix("encoder.layer.0.attention.self.query", 16),
        Matrix("pooler.dense", 32)
    ], 0);

    private static WeightSlice Matrix(string name, int residentMiB) =>
        new(name + ".weight", "m", 0, residentMiB * MiB / 2, "BF16", [residentMiB * 256, 1024]);

    [Fact]
    public void NarrowHeadGroupsBoundAttentionAndReuseItsWorkspaceForOutput()
    {
        const int length = 8192, width = 1024, heads = 16, expansion = 4096;
        const long state = (long)length * width;
        var plan = HeadGroupPlan.Select(length, width, heads, 1);
        Assert.Equal(1, plan.Count);
        Assert.InRange(plan.Elements, 3 * state, 4 * state);
        int rows = plan.DenseRows(length, width, expansion, 1);
        Assert.True(rows > 1);
        Assert.True(2 * state + rows * (8L * expansion + 4L * width) <= plan.Elements);
        Assert.Equal(default, HeadGroupPlan.Select(length, width, heads, 1024));
        Assert.Throws<InvalidDataException>(() => HeadGroupPlan.Select(length, width, 15, 1));
        Assert.Throws<InvalidDataException>(() => HeadGroupPlan.Select(length, width, heads, 0));
    }

    [Fact]
    public void ImageGridsRetainDenseTurnsForSmallInputsAndShrinkUnderPressure()
    {
        Assert.Equal(default, HeadGroupPlan.ForImage(4, 1024, 16, 4096, 1));
        Assert.Equal(default, HeadGroupPlan.ForImage(32, 1024, 16, 4096, 8));
        foreach (int length in new[] { 64, 197, 1374, 8192 })
        {
            long previous = 0;
            for (int tile = 1; tile <= 16; ++tile)
            {
                var plan = HeadGroupPlan.ForImage(length, 1024, 16, 4096, tile);
                long state = (long)length * 1024;
                long dense = 10 * state + Math.Max(2L * tile * length * 16, 2L * tile * 4096);
                long actual = dense;
                if (plan.Count != 0)
                {
                    int rows = plan.DenseRows(length, 1024, 4096, tile, 11);
                    actual = state + Math.Max(plan.Elements, 2 * state + rows * (11L * 4096 + 4L * 1024));
                    int unary = plan.DenseRows(length, 1024, 4096, tile, 3);
                    int projection = plan.OutputRows(length, 1024);
                    Assert.InRange(unary, rows, length);
                    Assert.InRange(projection, unary, length);
                    Assert.True(2 * state + unary * (3L * 4096 + 4L * 1024) <= actual - state);
                    Assert.True(2 * state + projection * 3L * 1024 <= plan.Elements);
                }
                Assert.InRange(actual, previous, dense);
                previous = actual;
            }
        }
        Assert.Throws<InvalidDataException>(() => default(HeadGroupPlan).OutputRows(197, 1024));
        Assert.Throws<InvalidDataException>(() => new HeadGroupPlan(1, 1, 6).OutputRows(3, 1));
    }

    [Theory]
    [InlineData("encoder.layer.0.mlp.weights_in")]
    [InlineData("encoder.layer.0.mlp.weights_out")]
    [InlineData("encoder.stages.1.layers.2.pwconv1")]
    [InlineData("encoder.stages.1.layers.2.pwconv2")]
    [InlineData("stages.1.layers.2.pointwise_conv1")]
    [InlineData("stages.1.layers.2.pointwise_conv2")]
    [InlineData("encoder.layers.1.downsample.reduction")]
    [InlineData("encoder.layer.0.attention.proj")]
    public void OnlyLinearImageProjectionsCanBeStreamed(string name)
    {
        var matrix = Matrix(name, 16);
        Assert.Equal(16 * MiB, ProjectionTiles.ResidentBytes(matrix));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(matrix with { Dimensions = [4096, 1024, 1] }));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(matrix with { Dimensions = [4096, 1024, 1, 1] }));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(Matrix(name[(name.LastIndexOf('.') + 1)..], 16)));
    }

    [Theory]
    [InlineData("classifier")]
    [InlineData("pre_classifier")]
    [InlineData("class_labels_classifier")]
    [InlineData("cls_classifier")]
    [InlineData("distillation_classifier")]
    [InlineData("classifier.0")]
    [InlineData("classifier.1")]
    [InlineData("classifier.3")]
    [InlineData("mobile.head.classifier")]
    public void StreamOnlyKnownMatrixHeads(string name)
    {
        var head = Matrix(name, 86);
        Assert.Equal(86 * MiB, ProjectionTiles.ResidentBytes(head));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(head with { Dimensions = [1024] }));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(head with { Dimensions = [22016, 1024, 1, 1] }));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(Matrix("decode_head." + name, 86)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SplitQueriesWithinASingleWindowWhenTheScoreMatrixExceedsMemory(bool continuous)
    {
        var windows = new WindowGeometry("", 128, 4, 4, 32, [1], [1024], [32], [4096],
            false, 0, 0, 0, 0, 0)
        {
            Image = new(128, 32768, false, false, null, continuous ? [512] : null,
                continuous ? [new(0, 0)] : null)
        };
        windows.ValidateImage();
        var model = new PipelineNetwork(PipelineFamily.Windowed, 1, 1024, 4096, 32, 1024, Windows: windows);
        var layout = model.Measure([
            new("embeddings.patch_embeddings.projection.weight", "m", 0, 98304, "BF16", [1024, 3, 4, 4]),
            Matrix("encoder.layers.0.blocks.0.attention.self.query", 4), Matrix("classifier", 128)
        ], 0);
        long[] Workspace(int tile) => windows.ImageWorkspace(0, 128 * 128, tile, false);
        Assert.True(Workspace(1024)[1] > 1024 * MiB);
        Assert.True(Workspace(16)[1] < 128 * MiB);
        var device = new PipelineDevice(Guid.NewGuid(), 180 * MiB, 128 * MiB, 10, 100, 1, false);
        var planner = new DevicePlanner(layout, 64 * MiB, Workspace(1024), [device], 0, 0);
        var plan = planner.PlanWithTiles(0, 3, 3, 1, new(1024, 1, 1024), Workspace,
            block => windows.ImageTransferBytes(block));
        Assert.InRange(plan.PrefillChunkTokens, 1, 1023);
        Assert.Equal(3, plan.Stages.Length);
        Assert.True(plan.Stages[^1].StreamFromBytes > 0);
        Assert.All(plan.Stages, stage => Assert.True(stage.Stage.MemoryBytes <= device.MemoryBytes));
    }

    private static DevicePlanner Planner(PipelineLayout layout, long memory, long disk = 4096) =>
        new(layout, 64 * MiB, new long[layout.Blocks.Length],
            [new(Guid.NewGuid(), memory * MiB, disk * MiB, 10, 100, 1, false)], 0, 0);

    [Theory]
    [InlineData(448, 256, false)]
    [InlineData(216, 24, false)]
    [InlineData(193, 1, false)]
    [InlineData(132, 64, true)]
    [InlineData(69, 1, true)]
    public void AdaptiveTileUsesTheLargestResidentTileBeforeStreaming(int capacity, int expected, bool streamed)
    {
        long[] Workspace(int tile) => [tile * MiB, 0, 0];
        var worker = new PipelineDevice(Guid.NewGuid(), capacity * MiB, 128 * MiB, 10, 100, 1, false);
        var planner = new DevicePlanner(Layout, 64 * MiB, Workspace(256), [worker], 0, 0);
        var plan = planner.PlanWithTiles(0, 3, 3, 1, new(256, 1, 256), Workspace);
        Assert.Equal(expected, plan.PrefillChunkTokens);
        Assert.Equal(streamed, plan.Stages[0].StreamFromBytes > 0);
        Assert.Equal(88 * MiB, plan.Stages.Sum(p => p.Stage.DownloadBytes));
        Assert.All(plan.Stages, stage => Assert.True(stage.Stage.MemoryBytes <= worker.MemoryBytes));
    }

    [Theory]
    [InlineData(true, 132, 64, true)]
    [InlineData(false, 132, 64, true)]
    [InlineData(true, 216, 24, false)]
    [InlineData(false, 216, 24, false)]
    public void ExplicitLimitAppliesDuringEveryFallback(bool online, int ceiling, int rows, bool streamed)
    {
        long[] Workspace(int tile) => [tile * MiB, 0, 0];
        var worker = new PipelineDevice(Guid.NewGuid(), 2048 * MiB, 128 * MiB, 10, 100, 1, false);
        var planner = new DevicePlanner(Layout, 64 * MiB, Workspace(256), online ? [worker] : [], 0, 0);
        var budget = new GenerationBudget(256, 1, 256);
        var plan = planner.PlanWithTiles(ceiling * MiB, 3, 3, 1, budget, Workspace);
        Assert.Equal(rows, plan.PrefillChunkTokens);
        Assert.Equal(streamed, plan.Stages[0].StreamFromBytes > 0);
        Assert.All(plan.Stages, stage =>
        {
            Assert.True(stage.Stage.MemoryBytes <= stage.MemoryLimit);
            Assert.True(stage.MemoryLimit <= ceiling * MiB);
            Assert.Equal(online ? worker.Id : (Guid?)null, stage.PreferredDevice);
        });
        Assert.Throws<StageCapacityException>(() => planner.PlanWithTiles(69 * MiB - 1, 3, 3, 1, budget, Workspace));
        Assert.Throws<StageCapacityException>(() => planner.Plan(ceiling * MiB, 3, 3, 1));
        if (online)
            Assert.Equal(256, planner.PlanWithTiles(0, 3, 3, 1, budget, Workspace).PrefillChunkTokens);
    }

    [Fact]
    public void TilingCannotCreateStorageOrOmitTheLastActivation()
    {
        long[] Workspace(int tile) => [tile * MiB, 0, 0];
        foreach (var (memory, disk) in new[] { (68, 128), (256, 63) })
        {
            var device = new PipelineDevice(Guid.NewGuid(), memory * MiB, disk * MiB, 10, 100, 1, false);
            var planner = new DevicePlanner(Layout, 64 * MiB, Workspace(256), [device], 0, 0);
            Assert.Throws<StageCapacityException>(() => planner.PlanWithTiles(0, 3, 3, 1, new(256, 1, 256), Workspace));
        }
    }

    [Theory]
    [InlineData(20, 1_048_576, 128, 1, 28, 1)]
    [InlineData(100_000, 1_048_576, 128, 1, 16, 8)]
    [InlineData(20, 1, 128, 1, 16, 8)]
    [InlineData(20, 1_048_576, 8, 1, 16, 8)]
    [InlineData(20, 1_048_576, 128, 2, 16, 8)]
    [InlineData(20, 0, 128, 1, 16, 8)]
    public void TransferAndMatrixPassesDecideWhetherToCombineStages(double networkMbps, int boundaryBytes,
        int diskMiB, int windows, int expectedTile, int expectedStages)
    {
        var network = new PipelineNetwork(PipelineFamily.Encoder, 6, 1024, 4096, 8, 512);
        var layout = network.Measure([Matrix("embeddings.word_embeddings", 16),
            .. Enumerable.Range(0, 6).Select(i => Matrix($"encoder.layer.{i}.attention.self.query", 16)),
            Matrix("pooler.dense", 16)], 0);
        static long[] Workspace(int tile) => Enumerable.Repeat(tile * MiB, 8).ToArray();
        var pc = new PipelineDevice(Guid.NewGuid(), 96 * MiB, diskMiB * MiB, 10, networkMbps, 0, false);
        var planner = new DevicePlanner(layout, 64 * MiB, Workspace(28), [pc], 0, 0);
        var plan = planner.PlanWithTiles(0, 0, 8, windows, new(512, 1, 28), Workspace,
            _ => boundaryBytes == 0 ? null : boundaryBytes);
        Assert.Equal(expectedTile, plan.PrefillChunkTokens);
        Assert.Equal(expectedStages, plan.Stages.Length);
        Assert.Equal(64 * MiB, plan.Stages.Sum(p => p.Stage.DownloadBytes));
        Assert.All(plan.Stages, placement =>
        {
            Assert.Equal(expectedStages == 1, placement.StreamFromBytes > 0);
            Assert.True(placement.Stage.MemoryBytes <= pc.MemoryBytes && placement.Stage.DownloadBytes <= pc.DiskBytes);
        });
    }

    [Fact]
    public void FittingLayerPlansAndOfflinePlansStayResident()
    {
        // With 200 MiB the whole model is too large but each of two ranges fits.
        foreach (var planner in new[] { Planner(Layout, 256), Planner(Layout, 200),
            new DevicePlanner(Layout, 64 * MiB, [0, 0, 0], [], 0, 0) })
        {
            var ordinary = planner.Plan(0, 0, 3, 1);
            var result = planner.PlanWithStreaming(0, 0, 3, 1);
            Assert.Equal(ordinary, result);
            Assert.All(result, p => Assert.Equal(0, p.StreamFromBytes));
        }
    }

    [Fact]
    public void OnlyTheOperatorThatExceedsCapacityIsStreamed()
    {
        var planner = Planner(Layout.WithAllocationMargin(15), 105);
        Assert.Throws<StageCapacityException>(() => planner.Plan(0, 3, 3, 1));
        var result = planner.PlanWithStreaming(0, 3, 3, 1);
        Assert.Equal(3, result.Length);
        Assert.Equal(128 * MiB, result[0].StreamFromBytes);
        Assert.Equal(0, result[1].StreamFromBytes);
        Assert.Equal(0, result[2].StreamFromBytes);
        Assert.InRange(result[0].Stage.MemoryBytes, 68 * MiB, 69 * MiB);
        Assert.Equal(88 * MiB, result.Sum(p => p.Stage.DownloadBytes));
        Assert.All(result, p => Assert.True(p.Stage.MemoryBytes <= 105 * MiB));
    }

    [Fact]
    public void ThresholdDependsOnThePcAndIncludesEachTileOnlyOnce()
    {
        var small = Assert.Single(Planner(Layout, 95).PlanWithStreaming(0, 1, 3, 1));
        var larger = Assert.Single(Planner(Layout, 120).PlanWithStreaming(0, 1, 3, 1));
        Assert.Equal(32 * MiB, small.StreamFromBytes);
        Assert.Equal(84 * MiB, small.Stage.MemoryBytes);
        Assert.Equal(128 * MiB, larger.StreamFromBytes);
        Assert.Equal(116 * MiB, larger.Stage.MemoryBytes);
        Assert.Equal(small.Stage.DownloadBytes, larger.Stage.DownloadBytes);
        Assert.Throws<StageCapacityException>(() => Planner(Layout, 120, 63).PlanWithStreaming(0, 1, 3, 1));
    }

    [Fact]
    public void OneOversizedVocabularyKeepsOtherLayersOnTheSecondPc()
    {
        PipelineDevice Device() => new(Guid.NewGuid(), 96 * MiB, 4096 * MiB, 10, 100, 1, false);
        var planner = new DevicePlanner(Layout, 64 * MiB, [0, 0, 0], [Device(), Device()], 0, 0);
        var plan = planner.PlanWithStreaming(0, 0, 3, 1);
        Assert.Equal(2, plan.Length);
        Assert.NotEqual(plan[0].PreferredDevice, plan[1].PreferredDevice);
        Assert.Equal(128 * MiB, plan[0].StreamFromBytes);
        Assert.Equal(0, plan[1].StreamFromBytes);
        Assert.Equal(88 * MiB, plan.Sum(p => p.Stage.DownloadBytes));
    }

    [Fact]
    public void SharedVocabularyHasOneTransferWhenTheEndsAreTogether()
    {
        var tied = (Network with { TiedOutputEmbedding = true }).Measure(
            [Matrix("embeddings.word_embeddings", 128), Matrix("encoder.layer.0.attention.self.query", 16)], MiB);
        var single = Assert.Single(Planner(tied, 96).PlanWithStreaming(0, 1, 3, 1));
        Assert.Equal(73 * MiB, single.Stage.DownloadBytes);
        Assert.Equal(85 * MiB, single.Stage.MemoryBytes);
        Assert.Equal(128 * MiB, single.StreamFromBytes);
        var split = Planner(tied, 96).PlanWithStreaming(0, 3, 3, 1);
        Assert.Equal(139 * MiB, split.Sum(s => s.Stage.DownloadBytes));
        Assert.Equal(128 * MiB, split[0].StreamFromBytes);
        Assert.Equal(128 * MiB, split[^1].StreamFromBytes);
    }

    [Fact]
    public void TiedVocabularyStartsAtTheBridgeAndIsCountedOnceInTheFinalRange()
    {
        var network = Network with { Layers = 3, TiedOutputEmbedding = true, TiedStart = 2 };
        var vocabulary = Matrix("embeddings.word_embeddings", 64);
        var layout = network.Measure([vocabulary, Matrix("embeddings.position_embeddings", 32),
            Matrix("encoder.layer.0.attention.self.query", 8), Matrix("encoder.layer.2.attention.self.value", 16),
            Matrix("pooler.dense", 4)], 0);
        Assert.False(network.Includes(vocabulary.Name, new(0, 2)));
        Assert.True(network.Includes(vocabulary.Name, new(2, 1)));
        Assert.False(network.Includes(vocabulary.Name, new(3, 1)));
        Assert.True(network.Includes(vocabulary.Name, new(4, 1)));

        var devices = new PipelineDevice[]
        {
            new(Guid.NewGuid(), 104 * MiB, 20 * MiB, 10, 100, 1, false),
            new(Guid.NewGuid(), 148 * MiB, 42 * MiB, 10, 100, 1, false)
        };
        var planner = new DevicePlanner(layout, 64 * MiB, new long[5], devices, 0, 0);
        foreach (int count in new[] { 0, 2 })
        {
            var plan = planner.PlanWithStreaming(0, count, 2, 1);
            Assert.Equal(2, plan.Length);
            Assert.Equal(new BlockStage(new(0, 2), 104 * MiB, 20 * MiB), plan[0].Stage);
            Assert.Equal(new BlockStage(new(2, 3), 148 * MiB, 42 * MiB), plan[1].Stage);
            Assert.Equal(devices[0].Id, plan[0].PreferredDevice);
            Assert.Equal(devices[1].Id, plan[1].PreferredDevice);
            Assert.All(plan, p => Assert.Equal(0, p.StreamFromBytes));
        }
        var separate = Planner(layout, 96).PlanWithStreaming(0, 5, 5, 1);
        Assert.Equal(94 * MiB, separate.Sum(p => p.Stage.DownloadBytes));
        Assert.Equal([0L, 0L, 64 * MiB, 0L, 64 * MiB], separate.Select(p => p.StreamFromBytes));
        var together = Assert.Single(Planner(layout, 140).PlanWithStreaming(0, 1, 1, 1));
        Assert.Equal(62 * MiB, together.Stage.DownloadBytes);
        Assert.Equal(64 * MiB, together.StreamFromBytes);
    }

    [Fact]
    public void EveryBridgePositionMatchesExhaustiveCuts()
    {
        var rng = new Random(710);
        for (int n = 2; n <= 8; n++)
        for (int bridge = 0; bridge < n; bridge++)
        {
            var network = Network with { Layers = n - 2, TiedStart = bridge };
            var baseCost = Enumerable.Range(0, n).Select(_ => new BlockFootprint(rng.Next(1, 200), rng.Next(1, 100))).ToArray();
            var scratch = Enumerable.Range(0, n).Select(_ => (long)rng.Next(100)).ToArray();
            var matrix = new BlockFootprint(rng.Next(1, 200), rng.Next(1, 100));
            var costs = baseCost.ToArray();
            costs[bridge] += matrix;
            costs[^1] += matrix;
            var layout = new PipelineLayout(network, costs, default, 0) { Tied = matrix };
            for (int stages = 1; stages <= n; stages++)
            {
                var plan = PipelinePlanner.PlaceBlocks(layout, 0, 1000, stages, n, scratch);
                Assert.Equal(Best(0, stages), plan.Max(s => s.MemoryBytes));
                foreach (var stage in plan)
                {
                    var range = stage.Range;
                    Assert.Equal(Cost(range.Start, range.End).Resident, stage.MemoryBytes);
                    Assert.Equal(Cost(range.Start, range.End).Transfer, stage.DownloadBytes);
                }
            }

            BlockFootprint Cost(int start, int end)
            {
                bool contains = start <= bridge && bridge < end || end == n;
                var sum = baseCost[start..end].Aggregate((a, b) => a + b);
                if (contains) sum += matrix;
                return sum with { Resident = sum.Resident + scratch[start..end].Max() };
            }
            long Best(int start, int count) => count == 1 ? Cost(start, n).Resident :
                Enumerable.Range(start + 1, n - start - count + 1)
                    .Min(end => Math.Max(Cost(start, end).Resident, Best(end, count - 1)));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void StreamingAnEncoderDoesNotForceEveryGeneratedTokenToRereadTheDecoder(int requested)
    {
        var shape = new TransformerShape(2, 256, 512, 4, 2, 64, 4096, 4096, true, false, 10000, 1e-6);
        var tail = new AutoregressiveTail(2, shape, 32);
        var layout = Layout with { Feedback = tail };
        var job = new GenerationBudget(64, 16, 8);
        var plan = Planner(layout, 128).PlanWithStreaming(0, requested, 3, 1, job);
        Assert.Equal(requested, plan.Length);
        Assert.True(plan[0].StreamFromBytes > ProjectionTiles.All);
        Assert.NotEqual(ProjectionTiles.All, plan[^1].StreamFromBytes);
        Assert.True(plan[^1].Stage.MemoryBytes >= 64 * MiB + tail.Estimate(job, 64 * MiB));
        Assert.All(plan, p => Assert.True(p.Stage.MemoryBytes <= p.MemoryLimit));
        Assert.Equal(layout.Blocks.Sum(b => b.Transfer), plan.Sum(p => p.Stage.DownloadBytes));
    }

    [Fact]
    public void LearnedPositionsKeepDensePlacementUntilMemoryRequiresRows()
    {
        var position = Matrix("embeddings.position_embeddings", 128);
        var layout = Network.Measure([position], 0);
        var resident = Assert.Single(Planner(layout, 192).PlanWithStreaming(0, 1, 1, 1));
        var streamed = Assert.Single(Planner(layout, 68).PlanWithStreaming(0, 1, 1, 1));
        Assert.Equal(0, resident.StreamFromBytes);
        Assert.Equal(128 * MiB, streamed.StreamFromBytes);
        Assert.Equal(192 * MiB, resident.Stage.MemoryBytes);
        Assert.Equal(68 * MiB, streamed.Stage.MemoryBytes);
        Assert.Equal(position.Length, resident.Stage.DownloadBytes);
        Assert.Equal(position.Length, streamed.Stage.DownloadBytes);
        Assert.Throws<StageCapacityException>(() => Planner(layout, 67).PlanWithStreaming(0, 1, 1, 1));
    }

    [Theory]
    [InlineData("model.encoder.embed_positions")]
    [InlineData("model.decoder.embed_positions")]
    [InlineData("bert.embeddings.position_embeddings")]
    [InlineData("text_model.embeddings.position_embedding")]
    [InlineData("text_encoder.text_model.embeddings.position_embedding")]
    [InlineData("embeddings.x_position_embeddings")]
    [InlineData("embeddings.y_position_embeddings")]
    [InlineData("embeddings.w_position_embeddings")]
    [InlineData("embeddings.h_position_embeddings")]
    public void RowReadablePositionAliasesUseTheSameProjectionBudget(string name)
    {
        var table = Matrix(name, 128);
        Assert.Equal(128 * MiB, ProjectionTiles.ResidentBytes(table));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(table with { Dimensions = [1, 32768, 1024] }));
    }

    [Fact]
    public void DirectTensorAccessCannotUseTheProjectionAllowance()
    {
        var layout = Network.Measure([Matrix("vision_model.embeddings.position_embedding", 128),
            Matrix("encoder.layer.0.attention.self.query", 16), Matrix("custom", 16)], 0);
        Assert.Throws<StageCapacityException>(() => Planner(layout, 105).PlanWithStreaming(0, 0, 3, 1));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(Matrix("vision_model.embeddings.position_embedding", 128)));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(Matrix("untagged", 128)));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(Matrix("decoder.embedding", 128)));
        foreach (var role in new[] { "feed_forward.w1", "feed_forward.w2", "feed_forward.w3", "conv.in_proj",
                     "codebook_embedding", "depth_decoder.depth_embeddings.3.embedding", "depth_decoder.depth_linear" })
            Assert.Equal(32 * MiB, ProjectionTiles.ResidentBytes(Matrix(role, 32)));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(Matrix("proj_out", 128) with { DType = "I32" }));
        Assert.Equal(0, ProjectionTiles.ResidentBytes(Matrix("query", 128) with { Dimensions = [32, 32, 32] }));
    }
}
