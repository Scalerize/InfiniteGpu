using System.Globalization;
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
    [InlineData(true, 3, false)]
    [InlineData(false, 4, false)]
    [InlineData(true, 2, true)]
    [InlineData(false, 3, true)]
    public async Task FourBitColumnsReadEachPackedByteOnce(bool flat, int ranks, bool smallBias)
    {
        // A small bias can enter the metadata scan. In that case the
        // emitted shards must reuse it without downloading the bytes again.
        int channels = smallBias ? 131 : 2 * TensorLayout.MaxRank + 11;
        int prefetched = smallBias ? channels * sizeof(float) : 0;
        var fixture = FourBitFixture.Create(339, channels, 32, flat);
        await VerifyReadsAsync(fixture.Model, fixture.Inputs, ranks, prefetched, smallBias ? 1 + ranks * 3 : ranks * 4);
    }

    [Theory]
    [InlineData(false, 1, 131, 2)]
    [InlineData(false, 1, 523, 3)]
    [InlineData(true, 1, 131, 3)]
    [InlineData(true, 5, 525, 4)]
    public async Task QLinearReusesSharedScalarsAndReadsEveryChannelOnce(bool image, int groups, int channels, int ranks)
    {
        var fixture = QuantizedFixture.Create(image, groups, channels, true, false);
        int prefetched = 2 * (sizeof(float) + sizeof(byte)) + (image ? channels : 0);
        if (channels * sizeof(float) <= TensorLayout.MaxRank * 8)
            prefetched += channels * (sizeof(float) + (image ? sizeof(int) : 0));
        await VerifyReadsAsync(fixture.Model, fixture.Inputs, ranks, prefetched);
    }

    [Fact]
    public async Task RejectsBothTheRawAndSerializedHeaderOverflowBeforeReadingData()
    {
        const int length = sizeof(long) * TensorLayout.MaxRank;
        var model = Graphs.Model("metadata");
        var data = Enumerable.Range(0, length).Select(i => (byte)(i * 3)).ToArray();
        model.Graph.Initializer.Add(new TensorProto
        {
            Name = "shape", DataType = 7, DataLocation = TensorProto.Types.DataLocation.Default,
            Dims = { TensorLayout.MaxRank }, RawData = ByteString.CopyFrom(data)
        });
        model.Graph.Node.Add(Op("Identity", ["shape"], "y"));
        model.Graph.Output.Add(Tensor("y", 7, TensorLayout.MaxRank));
        var original = model.ToByteArray();
        await WithExternalFileAsync(model, async (hub, trace, package, source, _) =>
        {
            foreach (int budget in new[] { length - 1, original.Length - 1 })
            {
                await Assert.ThrowsAsync<NotSupportedException>(() =>
                    PinnedOnnxPackage.PrepareAsync(hub, package, source, budget, default));
                Assert.Empty(trace.Reads);
            }
            var ready = await PinnedOnnxPackage.PrepareAsync(hub, package, source, original.Length, default);
            Assert.Equal(original, ready.Graph);
            Assert.Single(trace.Reads);
        });
    }

    private static Task VerifyReadsAsync(ModelProto model, NamedOnnxValue[] inputs, int ranks, int prefetched,
        int? expectedRequests = null)
    {
        var original = model.ToByteArray();
        return WithExternalFileAsync(model, async (hub, trace, package, source, offset) =>
        {
            var index = await PinnedOnnxPackage.PrepareAsync(hub, package, source, default);
            var spec = new OnnxCompilationDto(4 << 20, 32, package, 1 << 20);
            var devices = Enumerable.Repeat(new StageCapacityDto(8 << 20, 1 << 30), ranks).ToArray();
            CompiledOnnxStage[] Compile(OnnxCompilationDto budget) => Compiler.CompileSource(
                index.Graph, inputs, 0, null, ranks, default, 1, devices, budget,
                index.Files, tensorParallel: true).ToArray();
            long total = package.WeightBytes - offset;
            Assert.Throws<NotSupportedException>(() => Compile(spec with { MaxTransferBytes = total - 1 }));
            var stages = Compile(spec);
            Assert.Equal(ranks + 1, stages.Length);
            Assert.Equal(prefetched, trace.Reads.Sum(r => r.End - r.Start + 1));
            if (expectedRequests != null && prefetched != 0)
                Assert.Equal((package.WeightBytes - prefetched, package.WeightBytes - 1), Assert.Single(trace.Reads));

            var materialized = new List<CompiledOnnxStage>();
            long bytes = 0;
            foreach (var stage in stages)
            {
                byte[] program = await PinnedOnnxPackage.ExpandAsync(hub,
                    spec with { MaxStageModelBytes = stage.MaterializedBytes }, stage.ModelBytes, default,
                    n => Interlocked.Add(ref bytes, n));
                materialized.Add(stage with { ModelBytes = program });
            }
            Assert.Equal(total, bytes + prefetched);
            if (expectedRequests.HasValue) Assert.Equal(expectedRequests.Value, trace.Reads.Count);
            long next = offset;
            foreach (var read in trace.Reads.OrderBy(r => r.Start))
            {
                Assert.Equal(next, read.Start);
                next = read.End + 1;
            }
            Assert.Equal(package.WeightBytes, next);
            Inference.Compare(original, materialized, inputs);
        });
    }

    private static async Task WithExternalFileAsync(ModelProto model,
        Func<HubClient, Trace, OnnxPackageDto, byte[], long, Task> verify)
    {
        const int offset = 17;
        using var data = new MemoryStream();
        data.Write(new byte[offset]);
        foreach (var weight in model.Graph.Initializer)
        {
            void External(string key, string value) =>
                weight.ExternalData.Add(new StringStringEntryProto { Key = key, Value = value });
            External("location", "w.bin");
            External("offset", data.Position.ToString(CultureInfo.InvariantCulture));
            External("length", weight.RawData.Length.ToString(CultureInfo.InvariantCulture));
            weight.DataLocation = TensorProto.Types.DataLocation.External;
            data.Write(weight.RawData.Span);
            weight.RawData = ByteString.Empty;
        }
        byte[] source = model.ToByteArray();
        var folder = Directory.CreateTempSubdirectory("InfiniteGPU-Packed-");
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "w.bin"), data.ToArray());
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "model.onnx"), source);
            using var trace = new Trace(folder.FullName);
            using var hub = new HubClient(trace);
            var package = new OnnxPackageDto(RepositoryFixture.Repository, RepositoryFixture.Revision,
                "model.onnx", source.Length, null, data.Length);
            await verify(hub, trace, package, source, offset);
        }
        finally { folder.Delete(true); }
    }
}
