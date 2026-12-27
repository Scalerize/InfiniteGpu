using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class PinnedProjectionTests
{
    [Fact]
    public async Task PrefetchedVectorReusesTheExactGraphReservationOnEveryBatch()
    {
        var m = Model("original-graph-name-retained-by-the-compiler");
        m.Graph.Input.Add(Tensor("x", 1, "batch", 4));
        m.Graph.Input.Add(Tensor("gain", 1));
        m.Graph.Initializer.Add(new TensorProto
        {
            Name = "w", DataType = 1, Dims = { 4 }, DataLocation = TensorProto.Types.DataLocation.External,
            ExternalData = { new StringStringEntryProto { Key = "location", Value = "w.bin" } }
        });
        m.Graph.Node.Add(Op("MatMul", ["x", "w"], "dot"));
        m.Graph.Node.Add(Op("Mul", ["dot", "gain"], "y"));
        m.Graph.Output.Add(Tensor("y", 1, "batch"));
        var header = m.ToByteArray();
        var raw = MemoryMarshal.AsBytes(new float[] { 1, 2, 3, 4 }.AsSpan()).ToArray();
        var folder = Directory.CreateTempSubdirectory("InfiniteGPU-OnnxPrefetched-");
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "model.onnx"), header);
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "w.bin"), raw);
            using var trace = new Trace(folder.FullName);
            using var hub = new HubClient(trace);
            var package = new OnnxPackageDto(RepositoryFixture.Repository, RepositoryFixture.Revision,
                "model.onnx", header.Length, null, raw.Length);
            var index = await PinnedOnnxPackage.PrepareAsync(hub, package, header, default);
            var spec = new OnnxCompilationDto(index.Graph.Length, 1, package, index.Graph.Length);
            NamedOnnxValue[] feeds = [Input("x", Enumerable.Range(0, 16).Select(i => (float)i).ToArray(), 4, 4),
                Input("gain", new[] { -1f })];
            var stage = Assert.Single(Compiler.CompileSource(index.Graph, feeds, 0,
                null, 0, default, 3, [new(1 << 20, 1 << 30)], spec, index.Files, canReplicateInputs: true));
            Assert.Same(index.Graph, stage.ModelBytes);
            Assert.Equal(index.Graph.LongLength, stage.MaterializedBytes);
            var results = new List<float>();
            for (int batch = 0; batch < 3; batch++)
            {
                var executable = await PinnedOnnxPackage.ExpandAsync(hub,
                    spec with { MaxStageModelBytes = stage.MaterializedBytes }, stage.ModelBytes, default);
                var sliced = InferenceTensors.Slice(feeds, batch, 3, stage.SliceInputNames).ToArray();
                results.AddRange(Inference.Run(executable, sliced)["y"].AsTensor<float>());
            }
            Assert.Equal(new[] { -20f, -60f, -100f, -140f }, results);
            Assert.Single(trace.Reads);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("Gemm", 2)]
    [InlineData("Gemm", 3)]
    [InlineData("MatrixVector", 3)]
    [InlineData("BatchedMatrixVector", 2)]
    [InlineData("VectorMatrix", 3)]
    public async Task UnevenMicrobatchesUseContiguousRangesAndPreserveSharedAndRowwiseArguments(string variant, int ranks)
    {
        // Keep the vector just beyond the compiler's shape-value prefetch.
        const int rows = 7, batches = 3, k = 2 * TensorLayout.MaxRank + 3, n = 17, prefix = 37, limit = 1 << 20;
        var model = Model();
        var graph = model.Graph;
        int[] shape = variant switch
        {
            "VectorMatrix" => [rows, k, n],
            "BatchedMatrixVector" => [rows, n, k],
            _ => [rows, k]
        };
        bool gemm = variant == "Gemm";
        int[] result = variant == "MatrixVector" ? [rows] : [rows, n];
        var weight = new TensorProto { Name = "w", DataType = 1, Dims = { k } };
        if (gemm) weight.Dims.Add(n);
        byte[] raw = MemoryMarshal.AsBytes(Samples(gemm ? k * n : k).AsSpan()).ToArray();
        weight.RawData = ByteString.CopyFrom(raw);
        graph.Initializer.Add(weight);
        graph.Input.Add(Batched("x", shape));
        graph.Input.Add(Batched("bias", result));
        graph.Input.Add(Tensor("scale", 1));
        if (gemm)
        {
            var op = Op("Gemm", ["x", "w", "bias"], "scaled");
            op.Attribute.Add(new AttributeProto { Name = "beta", Type = AttributeProto.Types.AttributeType.Float, F = 0.5f });
            graph.Node.Add(op);
        }
        else
        {
            graph.Node.Add(Op("MatMul", variant == "VectorMatrix" ? ["w", "x"] : ["x", "w"], "product"));
            graph.Node.Add(Op("Add", ["product", "bias"], "scaled"));
        }
        graph.Node.Add(Op("Mul", ["scaled", "scale"], "y"));
        graph.Output.Add(Batched("y", result));
        NamedOnnxValue[] feeds = [Input("x", Samples(shape.Aggregate((a, b) => a * b)), shape),
            Input("bias", Samples(result.Aggregate((a, b) => a * b)), result), Input("scale", new[] { -2f })];
        var reference = model.ToByteArray();
        weight.RawData = ByteString.Empty;
        weight.DataLocation = TensorProto.Types.DataLocation.External;
        weight.ExternalData.Add(new StringStringEntryProto { Key = "location", Value = "w.bin" });
        weight.ExternalData.Add(new StringStringEntryProto { Key = "offset", Value = "37" });
        var header = model.ToByteArray();
        var folder = Directory.CreateTempSubdirectory("InfiniteGPU-OnnxBatch-");
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "model.onnx"), header);
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "w.bin"), [.. new byte[prefix], .. raw]);
            using var trace = new Trace(folder.FullName);
            using var hub = new HubClient(trace);
            var package = new OnnxPackageDto(RepositoryFixture.Repository, RepositoryFixture.Revision,
                "model.onnx", header.Length, null, raw.Length + prefix);
            var index = await PinnedOnnxPackage.PrepareAsync(hub, package, header, default);
            var spec = new OnnxCompilationDto(limit, 16, package, limit);
            var pcs = Enumerable.Range(1, ranks).Select(i => new StageCapacityDto(i * limit, 1 << 30)).ToArray();
            CompiledOnnxStage[] Compile() => Compiler.CompileSource(index.Graph, feeds, 0,
                null, ranks, default, batches, pcs, spec, index.Files, tensorParallel: true, canReplicateInputs: true).ToArray();
            var stages = Compile();
            Assert.Equal(ranks + 1, stages.Length);
            Assert.All(stages, stage =>
            {
                Assert.Equal(["bias", "x"], Assert.IsType<string[]>(stage.SliceInputNames));
                Assert.Equal(batches, stage.MicroBatchCount);
            });
            Assert.Empty(trace.Reads);
            var combined = new List<float>();
            for (int batch = 0; batch < batches; ++batch)
            {
                if (batch == 1)
                {
                    var replay = Compile();
                    Assert.Equal(stages.Select(s => Convert.ToHexString(s.ModelBytes)), replay.Select(s => Convert.ToHexString(s.ModelBytes)));
                    stages = replay;
                }
                trace.Reads.Clear();
                var materialized = new List<CompiledOnnxStage>();
                foreach (var stage in stages)
                {
                    var reservation = spec with { MaxStageModelBytes = stage.MaterializedBytes };
                    byte[] bytes = await PinnedOnnxPackage.ExpandAsync(hub, reservation, stage.ModelBytes, default);
                    Assert.Equal(stage.MaterializedBytes, bytes.LongLength);
                    materialized.Add(stage with { ModelBytes = bytes });
                }
                Assert.Equal(ranks, trace.Reads.Count);
                long position = prefix;
                foreach (var read in trace.Reads.OrderBy(r => r.Start))
                {
                    Assert.Equal(position, read.Start);
                    position = read.End + 1;
                }
                Assert.Equal(raw.Length + prefix, position);
                var sliced = InferenceTensors.Slice(feeds, batch, batches, stages[0].SliceInputNames).ToArray();
                Assert.Same(feeds[^1], sliced[^1]);
                combined.AddRange(Inference.Compare(reference, materialized, sliced)["y"].AsTensor<float>());
            }
            Assert.Equal(Inference.Run(reference, feeds)["y"].AsTensor<float>().ToArray(), combined);
        }
        finally { folder.Delete(true); }

        static float[] Samples(int count) => Enumerable.Range(0, count).Select(i => (i % 7 - 3) / 8f).ToArray();
        static ValueInfoProto Batched(string name, int[] dims) => Tensor(name, 1, ["batch", .. dims.Skip(1).Cast<object>()]);
    }
}
