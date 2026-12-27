using Google.Protobuf;
using System.Diagnostics;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class ProjectionSubdivisionTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private sealed class VirtualWeight(long bytes) : MemoryStream
    {
        public override long Length => bytes;
        public override int Read(Span<byte> buffer) => throw new InvalidOperationException("Unexpected weight read");
    }

    private long StartPlanMeasurement()
    {
        // The lifetime of the immutable schemas is the process, not a plan. Report
        // their one-time allocation separately from the cost of subdividing a model.
        long baseline = GC.GetAllocatedBytesForCurrentThread();
        _ = LibrarySchemas.Standard;
        _ = OperatorSchemas.Standard;
        output.WriteLine($"Schema initialization: {GC.GetAllocatedBytesForCurrentThread() - baseline} allocated bytes.");
        return GC.GetAllocatedBytesForCurrentThread();
    }

    [Fact]
    public void AutomaticPlacementComparesLayerAndTensorPlansOnAdmittedDevicesOnly()
    {
        var m = Matrix(384, 257);
        m.Graph.Output.Clear();
        m.Graph.Initializer.Add(Weight("head", 257, 48));
        m.Graph.Node.Add(Op("MatMul", ["y", "head"], "result"));
        m.Graph.Output.Add(Tensor("result", 1, "batch", 48));
        var inputs = new[] { Input("x", Data(4 * 384), 4, 384) };
        var model = m.ToByteArray();
        const long target = 850_000;
        var device = new StageCapacityDto(2_000_000, 128L << 20);
        var tiny = new StageCapacityDto(4096, 128L << 20);
        CompiledOnnxStage[] Compile(int count, StageCapacityDto[] pcs, OnnxCompilationDto? limits = null) =>
            Compiler.CompileSource(model, inputs, target, null, count, default, 1, pcs, limits).ToArray();
        var layers = Compile(0, [device]);
        var projected = Compile(0, [device, device]);
        Assert.Equal(2, layers.Length);
        Assert.Equal(3, projected.Length);
        Assert.Equal([0, 1], projected[^1].PredecessorIndices);
        Assert.All(projected[..2], branch => Assert.Empty(branch.PredecessorIndices));
        Assert.True(projected.Max(p => p.EstimatedMemoryBytes) < layers.Max(p => p.EstimatedMemoryBytes));
        Assert.All(projected, stage => Assert.InRange(stage.EstimatedMemoryBytes, 1, target));
        Assert.True(projected.Sum(s => s.MaterializedBytes) > layers.Sum(s => s.MaterializedBytes));
        // Price and target filtering already happened on the server. An unusable
        // second device, a fixed request or a hard transfer cap cannot be bypassed.
        Assert.Equal(2, Compile(0, [device, tiny]).Length);
        Assert.Equal(2, Compile(2, [device, device]).Length);
        Assert.Equal(2, Compile(0, [device, device], new OnnxCompilationDto(1 << 20, 2)).Length);
        var package = new OnnxPackageDto("test/weights", new string('b', 40), "model.onnx", model.Length, null, 1);
        var cap = new OnnxCompilationDto(1 << 20, 10, package, layers.Sum(s => s.MaterializedBytes));
        Assert.Equal(2, Compile(0, [device, device], cap).Length);
        var adaptive = new OnnxCompilationDto(1 << 20, 32) { MaxAutoMicroBatches = 3, MaxStageRuns = 64 };
        var horizontal = Compiler.CompileSource(model, inputs, 0, null, 0, default, 1, [device, device], adaptive).ToArray();
        Assert.All(horizontal, stage => Assert.Equal(1, stage.MicroBatchCount));
        Assert.Equal(3, horizontal.Length);
        Assert.Equal([0, 1], horizontal[^1].PredecessorIndices);
        Inference.Compare(model, horizontal, inputs);
        Inference.Compare(model, projected, inputs);
        Inference.Compare(model, layers, inputs);
    }

    [Fact]
    public void ProcessingAtOneLevelRequiresSeparateRamAndDiskPairs()
    {
        const long mib = 1L << 20;
        var ram = new StageCapacityDto(512 * mib, 64 * mib);
        var disk = new StageCapacityDto(256 * mib, 512 * mib);
        var both = new StageCapacityDto(512 * mib, 512 * mib);
        var wantsMemory = new PartitionNode { EstimatedMemoryBytes = 384 * mib, SerializedBytes = 4 * mib };
        var wantsStorage = new PartitionNode { EstimatedMemoryBytes = 256 * mib, SerializedBytes = 100 * mib };
        var needsBoth = new PartitionNode { EstimatedMemoryBytes = 384 * mib, SerializedBytes = 100 * mib };
        var budget = new StageBudget(0, [ram, disk]);
        Assert.Equal(2, budget.Concurrent([wantsStorage, wantsMemory]));
        Assert.Equal(0, budget.Concurrent([needsBoth]));
        Assert.Equal(1, budget.Concurrent([wantsStorage, wantsStorage]));
        Assert.Equal(2, new StageBudget(0, [both, ram]).Concurrent([wantsMemory, needsBoth]));
        Assert.Equal(0, new StageBudget(200 * mib, [both, both]).Concurrent([wantsMemory, needsBoth]));
    }

    [Fact]
    public void FourBandsSplitBothSixGiBProductsWithoutDownloadingEitherWeight()
    {
        const long gib = 1L << 30;
        const int rows = 32768, columns = 49152;
        const long bytes = (long)rows * columns * sizeof(float);
        Assert.Equal(6 * gib, bytes);
        var m = Model();
        m.Graph.Input.Add(Tensor("x", 1, 1, rows));
        m.Graph.Output.Add(Tensor("y", 1, 1, rows));
        var files = new Dictionary<string, long>();
        foreach (var (name, left, right) in new[] { ("up", rows, columns), ("down", columns, rows) })
        {
            files.Add(name + ".bin", bytes);
            m.Graph.Initializer.Add(new TensorProto
            {
                Name = name, DataType = 1, Dims = { left, right },
                DataLocation = TensorProto.Types.DataLocation.External,
                ExternalData =
                {
                    new StringStringEntryProto { Key = "location", Value = name + ".bin" },
                    new StringStringEntryProto { Key = "length", Value = bytes.ToString(System.Globalization.CultureInfo.InvariantCulture) }
                }
            });
        }
        m.Graph.Node.Add(Op("MatMul", ["x", "up"], "expanded"));
        m.Graph.Node.Add(Op("MatMul", ["expanded", "down"], "y"));
        var feeds = new[] { Input("x", new float[rows], 1, rows) };
        var pcs = Enumerable.Repeat(new StageCapacityDto(12 * gib, 20 * gib), 4).ToArray();
        var header = m.ToByteArray();
        var package = new OnnxPackageDto("test/weights", new string('b', 40), "model.onnx", header.Length, null, 2 * bytes);
        var limits = new OnnxCompilationDto(2047L << 20, 256, package, 32 * gib);
        var allocated = StartPlanMeasurement();
        var stages = Compiler.CompileSource(header, feeds, 0, null, 4, default, 1, pcs, limits, files, tensorParallel: true).ToArray();
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        output.WriteLine($"Pinned 12 GiB, four bands: {stages.Length} stages, {allocated} allocated bytes.");
        Assert.True(allocated < 16 * 1024 * 1024);
        // The four partial products are split at the source. Each next rank sums
        // its slice, avoiding a fifth PC and four complete activation downloads.
        Assert.Equal(9, stages.Length);
        Assert.All(stages[..4], stage => Assert.Empty(stage.PredecessorIndices));
        Assert.All(stages[4..8], stage => Assert.Equal([0, 1, 2, 3], stage.PredecessorIndices));
        Assert.Equal([4, 5, 6, 7], stages[8].PredecessorIndices);
        var models = stages.Select(stage => ModelProto.Parser.ParseFrom(stage.ModelBytes).Graph).ToArray();
        Assert.All(models[..4], stage => Assert.Equal(4, stage.Output.Count));
        Assert.All(models[4..8], stage =>
        {
            Assert.Equal(3, stage.Node.Count(node => node.OpType == "Add"));
            Assert.Equal("MatMul", stage.Node[^1].OpType);
        });
        Assert.Equal(3, models[^1].Node.Count);
        Assert.All(models[^1].Node, node => Assert.Equal("Add", node.OpType));
        Assert.Equal(4L * columns * sizeof(float), stages[4..8].Sum(s => s.TransferBytes));
        var bands = models.SelectMany(graph => graph.Initializer)
            .Where(weight => weight.DataLocation == TensorProto.Types.DataLocation.External)
            .Select(weight => weight.ExternalData.ToDictionary(item => item.Key, item => item.Value)).ToArray();
        Assert.Equal(8, bands.Length);
        foreach (string file in files.Keys)
        {
            var slots = bands.Where(b => b["location"] == file).ToArray();
            Assert.Equal(4, slots.Length);
            for (int i = 0; i < slots.Length; ++i)
            {
                Assert.DoesNotContain("igpu_stride", slots[i].Keys);
                Assert.Equal(bytes / 4, long.Parse(slots[i]["length"], System.Globalization.CultureInfo.InvariantCulture));
                Assert.Equal(i * bytes / 4, long.Parse(slots[i]["offset"], System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        // Even a PC with enough RAM cannot receive a self-contained two-GiB stage.
        Assert.Throws<NotSupportedException>(() =>
            Compiler.CompileSource(header, feeds, 0, null, 3, default, 1, pcs, limits, files, tensorParallel: true).ToArray());
    }

    [Fact]
    public void PlansNinetyGiBProjectionFromMetadataAlone()
    {
        const long gib = 1L << 30;
        const int rows = 196608, columns = 122880;
        const long total = (long)rows * columns * sizeof(float);
        Assert.Equal(90 * gib, total);
        using var stream = new VirtualWeight(total);
        var m = Model();
        m.Graph.Input.Add(Tensor("x", 1, 1, rows));
        m.Graph.Initializer.Add(new TensorProto
        {
            Name = "weights", DataType = 1, Dims = { rows, columns },
            DataLocation = TensorProto.Types.DataLocation.External,
            ExternalData =
            {
                new StringStringEntryProto { Key = "location", Value = "weights.bin" },
                new StringStringEntryProto { Key = "length", Value = "96636764160" }
            }
        });
        m.Graph.Node.Add(Op("MatMul", ["x", "weights"], "y"));
        m.Graph.Output.Add(Tensor("y", 1, 1, columns));
        NamedOnnxValue[] feeds = [Input("x", new float[rows], 1, rows)];
        var inputs = TensorLayout.ReadInputs(feeds);
        StageCapacityDto[] pcs = [new(30 * gib, 60 * gib), new(30 * gib, 60 * gib),
            new(20 * gib, 40 * gib), new(20 * gib, 40 * gib)];
        var budget = new StageBudget(0, pcs);
        var streams = new Dictionary<string, Stream> { ["weights.bin"] = stream };
        var allocated = StartPlanMeasurement();
        var start = Stopwatch.GetTimestamp();
        var plan = Partitioner.Plan(m, inputs, budget, 0, new OnnxWeights(streams), m.CalculateSize(), default);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        output.WriteLine($"90 GiB: {plan.Nodes.Count} stages, {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} ms, {allocated} bytes");
        Assert.True(allocated < 16 * 1024 * 1024);
        Assert.True(plan.RootNodes.Count > 4);
        Assert.Single(plan.LeafNodes);
        Assert.InRange(plan.Nodes.Sum(n => n.SerializedBytes), total, total + (1L << 20));
        Assert.All(plan.Nodes, n =>
        {
            Assert.InRange(n.EstimatedMemoryBytes, 1, 30 * gib);
            Assert.InRange(n.SerializedBytes, 1, Array.MaxLength);
        });

        var header = m.ToByteArray();
        var package = new OnnxPackageDto("test/weights", new string('a', 40), "model.onnx", header.Length, null, total);
        var limits = new OnnxCompilationDto(2047L << 20, 256, package, 128 * gib);
        start = Stopwatch.GetTimestamp();
        var stages = Compiler.CompileSource(header, feeds, 0, null, 0, default, 1, pcs, limits,
            new Dictionary<string, long> { ["weights.bin"] = total }).ToArray();
        output.WriteLine($"Pinned 90 GiB: {stages.Length} stages, {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} ms, " +
            $"{stages.Sum(stage => stage.ModelBytes.Length)} bytes of descriptors");
        long offset = 0;
        foreach (var stage in stages)
        {
            Assert.InRange(stage.MaterializedBytes, 1, limits.MaxStageModelBytes);
            var weights = ModelProto.Parser.ParseFrom(stage.ModelBytes).Graph.Initializer;
            foreach (var weight in weights.Where(t => t.DataLocation == TensorProto.Types.DataLocation.External))
            {
                var location = weight.ExternalData.ToDictionary(item => item.Key, item => item.Value);
                Assert.DoesNotContain("igpu_stride", location.Keys);
                Assert.Equal(offset.ToString(System.Globalization.CultureInfo.InvariantCulture), location["offset"]);
                offset += long.Parse(location["length"], System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        Assert.Equal(total, offset);
        Assert.True(stages.Sum(s => s.ModelBytes.Length) < (1 << 20));
    }

    private static float[] Data(int size) =>
        Enumerable.Range(0, size).Select(i => ((i * 11) % 37 - 18) / 32f).ToArray();

    private static TensorProto Weight(string name, params int[] shape)
    {
        var values = Data(shape.Aggregate(1, (a, b) => a * b));
        return new TensorProto
        {
            Name = name, DataType = 1, Dims = { shape.Select(n => (long)n) },
            RawData = ByteString.CopyFrom(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()))
        };
    }

    private static AttributeProto Int(string name, int value) =>
        new() { Name = name, Type = AttributeProto.Types.AttributeType.Int, I = value };

    private static AttributeProto Float(string name, float value) =>
        new() { Name = name, Type = AttributeProto.Types.AttributeType.Float, F = value };

    private static ModelProto Matrix(int rows = 127, int cols = 113)
    {
        var model = Model("single");
        var g = model.Graph;
        g.Input.Add(Tensor("x", 1, "batch", rows));
        g.Initializer.Add(Weight("weights", rows, cols));
        g.Node.Add(Op("MatMul", ["x", "weights"], "y"));
        g.Output.Add(Tensor("y", 1, "batch", cols));
        return model;
    }

    [Fact]
    public void OneNodeRunsOnHeterogeneousProvidersWithoutCopyingUnrelatedWeights()
    {
        var model = Matrix();
        var g = model.Graph;
        // Generated names must not shadow any original input.
        g.Input[0].Name = g.Node[0].Input[0] = "igt00000001";
        byte[] source = model.ToByteArray();
        NamedOnnxValue[] feeds = [Input("igt00000001", Data(3 * 127), 3, 127)];
        StageCapacityDto[] pcs = [new(54_000, 1 << 20), new(54_000, 1L << 30),
            new(45_000, 1L << 30), new(30_000, 1L << 30)];
        var stages = Compiler.CompileStages(source, feeds, 0, capacities: pcs).ToArray();
        Assert.Equal(4, stages.Length);
        Assert.All(stages[..3], stage => Assert.Empty(stage.PredecessorIndices));
        Assert.Equal([0, 1, 2], stages[3].PredecessorIndices);
        Assert.Equal("Concat", Assert.Single(Parser.Deserialize(stages[3].ModelBytes).Graph.Node).OpType);
        var pieces = stages[..3].Select(s => Parser.Deserialize(s.ModelBytes).Graph.Initializer.Single()).ToArray();
        Assert.Equal(113, pieces.Sum(t => t.Dims[1]));
        Assert.Equal(g.Initializer[0].RawData.Length, pieces.Sum(t => t.RawData.Length));
        for (int i = 0; i < 3; i++)
        {
            Assert.InRange(stages[i].EstimatedMemoryBytes, 1, pcs[i + 1].MemoryBytes);
            Assert.True(pieces[i].Dims[1] < 113);
        }
        Inference.Compare(source, stages, feeds);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public void ExplicitStageCountAndPublicSubmodelsRemainConsistent(int count)
    {
        var model = Matrix();
        var source = model.ToByteArray();
        NamedOnnxValue[] feeds = [Input("x", Data(127), 1, 127)];
        var stages = Compiler.Compile(source, feeds, 1 << 20, count);
        Assert.Equal(count, stages.Count);
        var plan = Partitioner.PartitionModel(model, feeds, 1 << 20, count);
        foreach (var part in plan.Nodes)
        {
            var compiled = Parser.CreateSubModel(model, part);
            Assert.Equal(stages[part.Id].ModelBytes, compiled.ToByteArray());
            compiled.Graph.Node[0].Output[0] = "changed";
        }
        Assert.Equal(source, model.ToByteArray());
        Inference.Compare(source, stages, feeds);
    }

    [Fact]
    public void UnevenMicroBatchesPreserveDynamicOutputsAndResiduals()
    {
        var model = Matrix(97, 97);
        var g = model.Graph;
        g.Node.Add(Op("Add", ["x", "y"], "z"));
        g.Output.Add(Tensor("z", 1, "batch", 97));
        var bytes = model.ToByteArray();
        var data = Data(97 * 5);
        var stages = Compiler.Compile(bytes, [Input("x", data, 5, 97)], 23500, 0, microBatchCount: 2);
        Assert.All(stages, s => Assert.InRange(s.EstimatedMemoryBytes, 1, 23500));
        Assert.Equal(["y", "z"], stages[^1].OutputNames);
        Inference.Compare(bytes, stages, [Input("x", data[..291], 3, 97)]);
        Inference.Compare(bytes, stages, [Input("x", data[291..], 2, 97)]);
    }

    [Theory]
    [InlineData(true, true, "vector")]
    [InlineData(true, false, "full")]
    [InlineData(false, true, "broadcast")]
    [InlineData(false, false, "input")]
    [InlineData(false, false, "scalar")]
    public void GemmPreservesTransposesCoefficientsAndBiasBroadcasting(bool transA, bool transB, string bias)
    {
        var model = Matrix(67, 117);
        var g = model.Graph;
        int[] shape = transA ? [67, 3] : [3, 67];
        g.Input[0] = Tensor("x", 1, shape[0], shape[1]);
        var feeds = new List<NamedOnnxValue> { Input("x", Data(201), shape) };
        if (transB) g.Initializer[0] = Weight("weights", 117, 67);
        if (bias == "input")
        {
            g.Input.Add(Tensor("b", 1, 117));
            feeds.Add(Input("b", Data(117), 117));
        }
        else
        {
            int[] dimensions = bias switch { "vector" => [117], "full" => [3, 117], "broadcast" => [3, 1], _ => [] };
            g.Initializer.Add(Weight("b", dimensions));
        }
        var op = g.Node[0] = Op("Gemm", ["x", "weights", "b"], "y");
        op.Attribute.Add([Int("transA", transA ? 1 : 0), Int("transB", transB ? 1 : 0),
            Float("alpha", .25f), Float("beta", -.5f)]);
        var source = model.ToByteArray();
        var stages = Compiler.Compile(source, feeds, 19500);
        Assert.True(stages.Count >= 4);
        Assert.All(stages, s => Assert.InRange(s.EstimatedMemoryBytes, 1, 19500));
        Inference.Compare(source, stages, feeds.ToArray());
    }

    [Fact]
    public void CommonDimensionIsReducedWithBiasAppliedOnlyOnce()
    {
        var model = Matrix(2048, 1);
        var g = model.Graph;
        var op = g.Node[0] = Op("Gemm", ["x", "weights", "bias"], "y");
        op.Attribute.Add([Float("alpha", .5f), Float("beta", 3)]);
        g.Initializer.Add(Weight("bias", 1));
        var source = model.ToByteArray();
        NamedOnnxValue[] feeds = [Input("x", Data(2048), 1, 2048)];
        var stages = Compiler.Compile(source, feeds, 16_000);
        var parts = stages.Select(stage => Parser.Deserialize(stage.ModelBytes).Graph).ToList();
        Assert.Contains(parts.SelectMany(part => part.Node), n => n.OpType == "Add");
        Assert.Single(parts.SelectMany(part => part.Node), n => n.OpType == "Gemm" && n.Input.Contains("bias"));
        Inference.Compare(source, stages, feeds);
    }

    [Fact]
    public void SplitsTiedEmbeddingAndPreparedTransposeWithoutMaterializingEntireWeight()
    {
        var model = Model();
        var g = model.Graph;
        g.Input.Add(Tensor("ids", 7, "batch", 2));
        g.Initializer.Add(Weight("embedding", 119, 89));
        g.Node.Add(Op("Transpose", ["embedding"], "head"));
        g.Node.Add(Op("Gather", ["embedding", "ids"], "hidden"));
        g.Node.Add(Op("MatMul", ["hidden", "head"], "logits"));
        g.Output.Add(Tensor("logits", 1, "batch", 2, 119));
        NamedOnnxValue[] feeds = [Input("ids", new long[] { 117, 5, 1, 10 }, 2, 2)];
        var source = model.ToByteArray();
        var stages = Compiler.Compile(source, feeds, 29300);
        Assert.All(stages, stage =>
        {
            Assert.InRange(stage.EstimatedMemoryBytes, 1, 29300);
            Assert.DoesNotContain(Parser.Deserialize(stage.ModelBytes).Graph.Initializer, t => t.Name == "embedding");
        });
        Inference.Compare(source, stages, feeds);
    }

    [Fact]
    public void SupportsTypedLeftOperandAndConvolutionFilters()
    {
        var model = Model();
        var g = model.Graph;
        g.Input.Add(Tensor("x", 1, 99, 2));
        g.Initializer.Add(new TensorProto { Name = "left", DataType = 1, Dims = { 93, 99 }, FloatData = { Data(93 * 99) } });
        g.Node.Add(Op("MatMul", ["left", "x"], "y"));
        g.Output.Add(Tensor("y", 1, 93, 2));
        byte[] source = model.ToByteArray();
        NamedOnnxValue[] feeds = [Input("x", Data(198), 99, 2)];
        Inference.Compare(source, Compiler.Compile(source, feeds, 22500), feeds);

        model = Model();
        g = model.Graph;
        g.Input.Add(Tensor("x", 1, 1, 32, 4, 4));
        g.Initializer.Add(Weight("kernel", 65, 32, 3, 3));
        g.Initializer.Add(Weight("bias", 65));
        g.Node.Add(Op("Conv", ["x", "kernel", "bias"], "y"));
        g.Output.Add(Tensor("y", 1, 1, 65, 2, 2));
        source = model.ToByteArray();
        feeds = [Input("x", Data(512), 1, 32, 4, 4)];
        Inference.Compare(source, Compiler.Compile(source, feeds, 33700), feeds);
    }

    [Fact]
    public async Task DiskBackedCompilationUsesOnlyHeaderAndBoundedStageBytes()
    {
        var source = Matrix(257, 107).ToByteArray();
        using var stream = new MemoryStream(source);
        var indexed = await new OnnxSignatureReader(stream, default).IndexForCompilationAsync();
        Assert.True(indexed.Metadata.Length < 1024);
        NamedOnnxValue[] feeds = [Input("x", Data(257), 1, 257)];
        var stages = Compiler.CompileSource(indexed.Metadata, feeds, 800000, indexed.Streams, 0,
            default, 1, null, new OnnxCompilationDto(32_000, 10)).ToArray();
        Assert.InRange(stages.Length, 4, 10);
        Assert.All(stages, stage => Assert.InRange(stage.ModelBytes.Length, 1, 32_000));
        Inference.Compare(source, stages, feeds);
        Assert.Throws<InvalidOperationException>(() => Compiler.CompileSource(indexed.Metadata, feeds, 800000,
            indexed.Streams, 0, default, 1, null, new OnnxCompilationDto(32_000, 3)).ToArray());
    }

    [Fact]
    public async Task DiskBackedCompilationRejectsAnExistingExternalReference()
    {
        var model = Matrix();
        model.Graph.Initializer[0].ExternalData.Add(new StringStringEntryProto { Key = "location", Value = "x" });
        using var stream = new MemoryStream(model.ToByteArray());
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new OnnxSignatureReader(stream, default).IndexForCompilationAsync());
    }

    [Fact]
    public void GroupedConvolutionKeepsInputAndFilterGroupsAligned()
    {
        var m = Model();
        m.Graph.Input.Add(Tensor("x", 1, 1, 32, 4, 4));
        m.Graph.Initializer.Add(Weight("kernel", 64, 8, 3, 3));
        m.Graph.Initializer.Add(Weight("bias", 64));
        var op = Op("Conv", ["x", "kernel", "bias"], "y");
        op.Attribute.Add(Int("group", 4));
        m.Graph.Node.Add(op);
        m.Graph.Output.Add(Tensor("y", 1, 1, 64, 2, 2));
        NamedOnnxValue[] feeds = [Input("x", Data(512), 1, 32, 4, 4)];
        var bytes = m.ToByteArray();
        var stages = Compiler.Compile(bytes, feeds, 25000);
        Assert.True(stages.Count > 1);
        Inference.Compare(bytes, stages, feeds);
    }

    [Fact]
    public void PartialHalfPrecisionProductsAccumulateInFloatBeforeNarrowing()
    {
        const int rows = 2048;
        var m = Model();
        m.Graph.Input.Add(Tensor("x", 10, 1, rows));
        var weights = Enumerable.Range(0, rows).Select(i => (Float16)(i < rows / 2 ? 128f : -128f)).ToArray();
        m.Graph.Initializer.Add(new TensorProto
        {
            Name = "weights", DataType = 10, Dims = { rows, 1 },
            RawData = ByteString.CopyFrom(System.Runtime.InteropServices.MemoryMarshal.AsBytes(weights.AsSpan()))
        });
        m.Graph.Node.Add(Op("MatMul", ["x", "weights"], "half"));
        var cast = Op("Cast", ["half"], "y");
        cast.Attribute.Add(Int("to", 1));
        m.Graph.Node.Add(cast);
        m.Graph.Output.Add(Tensor("y", 1, 1, 1));
        NamedOnnxValue[] feeds = [Input("x", Enumerable.Repeat((Float16)1f, rows).ToArray(), 1, rows)];
        var bytes = m.ToByteArray();
        var stages = Compiler.Compile(bytes, feeds, 11200);
        Assert.True(stages.Count > 1);
        Inference.Compare(bytes, stages, feeds);
    }

    [Fact]
    public void IntegerMatMulKeepsPerChannelZeroPoints()
    {
        var model = Model();
        var g = model.Graph;
        g.Input.Add(Tensor("x", 2, 2, 127));
        g.Initializer.Add(new TensorProto { Name = "weights", DataType = 3, Dims = { 127, 79 },
            Int32Data = { Enumerable.Range(0, 127 * 79).Select(i => i % 53 - 23) } });
        g.Initializer.Add(new TensorProto { Name = "zero", DataType = 3, Dims = { 79 },
            Int32Data = { Enumerable.Range(0, 79).Select(i => i % 7 - 3) } });
        g.Node.Add(Op("MatMulInteger", ["x", "weights", "", "zero"], "y"));
        g.Output.Add(Tensor("y", 6, 2, 79));
        byte[] source = model.ToByteArray();
        NamedOnnxValue[] inputs = [Input("x", Enumerable.Range(0, 254).Select(i => (byte)i).ToArray(), 2, 127)];
        var stages = Compiler.Compile(source, inputs, 6800);
        Inference.Compare(source, stages, inputs);
    }
}
