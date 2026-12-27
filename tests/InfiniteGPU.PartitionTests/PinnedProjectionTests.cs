using System.Collections.Concurrent;
using System.Net;
using Google.Protobuf;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class PinnedProjectionTests
{
    [Theory]
    [InlineData(HubClient.GraphRanges.MaxRuns, true)]
    [InlineData(HubClient.GraphRanges.MaxRuns + 1, false)]
    public void StridedColumnsRespectTheWorkerRangeLimitBeforeDispatch(int rows, bool allowed)
    {
        // This older opset cannot use the masked, contiguous Gather lowering.
        // Dividing the columns needs one disjoint range per vocabulary row.
        var m = Model();
        m.OpsetImport[0].Version = 8;
        m.Graph.Input.Add(Tensor("indices", 7, 1));
        m.Graph.Initializer.Add(new TensorProto
        {
            Name = "table", Dims = { rows, 3 }, DataType = 1, DataLocation = TensorProto.Types.DataLocation.External,
            ExternalData = { new StringStringEntryProto { Key = "location", Value = "w.bin" } }
        });
        m.Graph.Node.Add(Op("Gather", ["table", "indices"], "y"));
        m.Graph.Output.Add(Tensor("y", 1, 1, 3));
        byte[] header = m.ToByteArray();
        long length = rows * 3L * sizeof(float);
        var package = new OnnxPackageDto("test/weights", new string('a', 40), "model.onnx", header.Length, null, length);
        var stages = Compiler.CompileSource(header, [Input("indices", new long[] { 0 }, 1)], 0,
            null, 0, default, 1, [new(4 << 20, 1 << 30)], new(400 << 10, 16, package, 2 << 20),
            new Dictionary<string, long> { ["w.bin"] = length });
        if (allowed)
            Assert.Equal(3, stages.SelectMany(s => ModelProto.Parser.ParseFrom(s.ModelBytes).Graph.Initializer)
                .Count(t => t.DataLocation == TensorProto.Types.DataLocation.External));
        else Assert.Throws<InvalidOperationException>(() => stages.ToArray());
    }

    [Fact]
    public void RemoteWeightsLandDirectlyInTheFinalModelBuffer()
    {
        const int weightBytes = 32 << 20;
        var m = Model();
        m.Graph.Initializer.Add(new TensorProto
        {
            Name = "w", Dims = { 8192, 1024 }, DataType = 1, DataLocation = TensorProto.Types.DataLocation.External,
            ExternalData =
            {
                new StringStringEntryProto { Key = "location", Value = "w.bin" },
                new StringStringEntryProto { Key = "offset", Value = "0" },
                new StringStringEntryProto { Key = "length", Value = weightBytes.ToString() }
            }
        });
        var stage = m.ToByteArray();
        using var source = new MemoryStream(stage);
        int length = (int)new OnnxSignatureReader(source, default).ReadPackage(2 * weightBytes, 4096).FinalBytes;
        long start = GC.GetAllocatedBytesForCurrentThread();
        var (model, parts) = PinnedOnnxPackage.Reserve(stage, length, default);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        var target = Assert.Single(parts).Target;
        Assert.Equal(weightBytes, target.Length);
        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray<byte>(target, out var storage));
        Assert.Same(model, storage.Array);
        Assert.InRange(allocated, length, length + (1 << 20));
        Assert.Throws<InvalidDataException>(() => PinnedOnnxPackage.Reserve(stage, length - 1, default));
    }

    private sealed class Trace(string folder) : DelegatingHandler(new RepositoryFixture(folder))
    {
        internal ConcurrentBag<(long Start, long End)> Reads { get; } = [];
        internal bool IgnoreRanges { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("w.bin", StringComparison.Ordinal))
                return await base.SendAsync(request, ct);
            var range = Assert.Single(request.Headers.Range!.Ranges);
            Reads.Add((range.From!.Value, range.To!.Value));
            if (IgnoreRanges) return new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[64]) };
            return await base.SendAsync(request, ct);
        }
    }

    [Fact]
    public async Task SmallTensorInOversizedFileOnlyDownloadsItsOwnRange()
    {
        var folder = Directory.CreateTempSubdirectory("InfiniteGPU-OnnxSlice-");
        try
        {
            var m = Model();
            m.Graph.Input.Add(Tensor("x", 1, 1, 16));
            m.Graph.Initializer.Add(new TensorProto
            {
                Name = "w", Dims = { 16, 16 }, DataType = 1, DataLocation = TensorProto.Types.DataLocation.External,
                ExternalData =
                {
                    new StringStringEntryProto { Key = "location", Value = "w.bin" },
                    new StringStringEntryProto { Key = "offset", Value = "512" },
                    new StringStringEntryProto { Key = "length", Value = "1024" }
                }
            });
            m.Graph.Node.Add(Op("MatMul", ["x", "w"], "y"));
            m.Graph.Output.Add(Tensor("y", 1, 1, 16));
            var remote = folder.CreateSubdirectory("remote");
            string path = Path.Combine(folder.FullName, "header.onnx");
            byte[] header = m.ToByteArray();
            await File.WriteAllBytesAsync(Path.Combine(remote.FullName, "model.onnx"), header);
            await File.WriteAllBytesAsync(Path.Combine(remote.FullName, "w.bin"), new byte[8192]);
            using var trace = new Trace(remote.FullName);
            using var hub = new HubClient(trace);
            var graph = await hub.DownloadGraphAsync(RepositoryFixture.Repository, RepositoryFixture.Revision,
                "model.onnx", path, 2048, default);
            using var source = File.OpenRead(path);
            var package = await PinnedOnnxPackage.InspectAsync(hub, graph, source, 2048, 1 << 20, default);
            Assert.NotNull(package);
            var index = await PinnedOnnxPackage.PrepareAsync(hub, package, header, default);
            var spec = new OnnxCompilationDto(2048, 16, package, 2048);
            var stage = Assert.Single(Compiler.CompileSource(index.Graph,
                [Input("x", new float[16], 1, 16)], 0, null, 0, default, 1,
                [new(64 << 10, 1 << 30)], spec, index.Files));
            Assert.Empty(trace.Reads);
            byte[] expanded = await PinnedOnnxPackage.ExpandAsync(hub, spec with
                { MaxStageModelBytes = stage.MaterializedBytes }, stage.ModelBytes, default);
            Assert.Equal(1024, ModelProto.Parser.ParseFrom(expanded).Graph.Initializer.Single().RawData.Length);
            Assert.Equal((512L, 1535L), Assert.Single(trace.Reads));
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(false, 9)]
    [InlineData(true, 11)]
    [InlineData(false, 12)]
    [InlineData(false, 13)]
    [InlineData(true, 17)]
    public async Task GatherSplitsVocabularyRowsAndPreservesNegativeIndices(bool narrow, int opset)
    {
        var folder = Directory.CreateTempSubdirectory("InfiniteGPU-OnnxLookup-");
        try
        {
            const int rows = 97, columns = 59;
            var m = Model();
            m.OpsetImport[0].Version = opset;
            m.Graph.Input.Add(Tensor("indices", narrow ? 6 : 7, "batch", 4));
            byte[] weight = System.Runtime.InteropServices.MemoryMarshal.AsBytes(
                Enumerable.Range(0, rows * columns).Select(i => (i % 43 - 21) / 8f).ToArray().AsSpan()).ToArray();
            var w = new TensorProto
            {
                Name = "table", Dims = { rows, columns }, DataType = 1, RawData = ByteString.CopyFrom(weight)
            };
            m.Graph.Initializer.Add(w);
            m.Graph.Node.Add(Op("Gather", ["table", "indices"], "y"));
            m.Graph.Output.Add(Tensor("y", 1, "batch", 4, columns));
            var reference = m.ToByteArray();
            w.RawData = ByteString.Empty;
            w.DataLocation = TensorProto.Types.DataLocation.External;
            w.ExternalData.Add(new StringStringEntryProto { Key = "location", Value = "w.bin" });
            var header = m.ToByteArray();
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "model.onnx"), header);
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "w.bin"), weight);
            using var trace = new Trace(folder.FullName);
            using var hub = new HubClient(trace);
            var package = new OnnxPackageDto(RepositoryFixture.Repository, RepositoryFixture.Revision,
                "model.onnx", header.Length, null, weight.Length);
            var index = await PinnedOnnxPackage.PrepareAsync(hub, package, header, default);
            var spec = new OnnxCompilationDto(32768, 16, package, 65536);
            int[] indices = [-1, -rows, 0, rows - 1, 37, 49, 50, 37];
            NamedOnnxValue[] feeds = [narrow ? Input("indices", indices, 2, 4)
                : Input("indices", indices.Select(i => (long)i).ToArray(), 2, 4)];
            StageCapacityDto[] pcs = [new(37000, 1 << 30), new(37000, 1 << 30)];
            var stages = Compiler.CompileSource(index.Graph, feeds, 0, null, 0, default,
                1, pcs, spec, index.Files).ToArray();
            Assert.Equal(3, stages.Length);
            var materialized = new List<CompiledOnnxStage>();
            foreach (var stage in stages)
                materialized.Add(stage with { ModelBytes = await PinnedOnnxPackage.ExpandAsync(hub, spec with
                    { MaxStageModelBytes = stage.MaterializedBytes }, stage.ModelBytes, default) });
            Inference.Compare(reference, materialized, feeds);
            Assert.Equal(2, trace.Reads.Count);
            Assert.Equal(weight.Length, trace.Reads.Sum(item => item.End - item.Start + 1));
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkersFetchOnlyTheirOwnIntervalsAndRejectUnboundedReads(bool integer)
    {
        var folder = Directory.CreateTempSubdirectory("InfiniteGPU-OnnxRanges-");
        try
        {
            const int rows = 97, columns = 59, start = 17;
            int count = rows * columns;
            byte[] weight = integer ? Enumerable.Range(0, count).Select(i => (byte)(i % 79)).ToArray() :
                System.Runtime.InteropServices.MemoryMarshal.AsBytes(
                    Enumerable.Range(0, count).Select(i => (i % 13 - 7) / 8f).ToArray().AsSpan()).ToArray();
            var m = Model();
            var g = m.Graph;
            g.Input.Add(Tensor("x", integer ? 2 : 1, 2, rows));
            var w = new TensorProto
            {
                Name = "w", Dims = { rows, columns }, DataType = integer ? 3 : 1, RawData = ByteString.CopyFrom(weight)
            };
            g.Initializer.Add(w);
            g.Node.Add(Op(integer ? "MatMulInteger" : "MatMul", ["x", "w"], "y"));
            g.Output.Add(Tensor("y", integer ? 6 : 1, 2, columns));
            var reference = m.ToByteArray();
            w.RawData = ByteString.Empty;
            w.DataLocation = TensorProto.Types.DataLocation.External;
            w.ExternalData.Add(new StringStringEntryProto { Key = "location", Value = "w.bin" });
            w.ExternalData.Add(new StringStringEntryProto { Key = "offset", Value = "17" });
            var header = m.ToByteArray();
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "model.onnx"), header);
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "w.bin"), [.. new byte[start], .. weight]);

            var graph = new HubGraph(RepositoryFixture.Repository, RepositoryFixture.Revision, "", "model.onnx", header.Length, null);
            using var trace = new Trace(folder.FullName);
            using var hub = new HubClient(trace);
            const int limit = 1 << 20;
            using var inspect = new MemoryStream(header);
            var package = await PinnedOnnxPackage.InspectAsync(hub, graph, inspect, 1024, limit, default);
            Assert.NotNull(package);
            Assert.Equal(weight.Length + start, package.WeightBytes);
            var index = await PinnedOnnxPackage.PrepareAsync(hub, package, header, default);
            var spec = new OnnxCompilationDto(limit, 16, package, limit);
            NamedOnnxValue[] feeds = [integer
                ? Input("x", Enumerable.Range(0, rows * 2).Select(i => (byte)i).ToArray(), 2, rows)
                : Input("x", Enumerable.Range(0, rows * 2).Select(i => (i % 7 - 3) / 8f).ToArray(), 2, rows)];
            long memory = integer ? 9300 : 33800;
            var capacities = new StageCapacityDto[] { new(memory, 1 << 30), new(memory, 1 << 30) };
            CompiledOnnxStage[] Compile(OnnxCompilationDto limits) => Compiler.CompileSource(index.Graph, feeds, 0,
                null, 0, default, 1, capacities, limits, index.Files).ToArray();
            Assert.Throws<InvalidDataException>(() => Compile(spec with { MaxTransferBytes = weight.Length - 1 }));
            var stages = Compile(spec);
            Assert.Equal(3, stages.Length);
            Assert.Empty(trace.Reads);
            var materialized = new List<CompiledOnnxStage>();
            long downloaded = 0;
            foreach (var stage in stages)
            {
                byte[] bytes = await PinnedOnnxPackage.ExpandAsync(hub, spec with
                    { MaxStageModelBytes = stage.MaterializedBytes }, stage.ModelBytes, default, n => downloaded += n);
                materialized.Add(stage with { ModelBytes = bytes });
            }
            Assert.Equal(weight.Length, downloaded);
            Inference.Compare(reference, materialized, feeds);
            long position = start;
            foreach (var range in trace.Reads.OrderBy(r => r.Start))
            {
                Assert.Equal(position, range.Start);
                position = range.End + 1;
            }
            Assert.Equal(weight.Length + start, position);
            Assert.Equal(integer ? 2 * rows : 2, trace.Reads.Count);
            trace.IgnoreRanges = true;
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => PinnedOnnxPackage.ExpandAsync(hub, spec with
                { MaxStageModelBytes = stages[0].MaterializedBytes }, stages[0].ModelBytes, default));
        }
        finally { folder.Delete(true); }
    }
}
