using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class PinnedProjectionTests
{
    [Theory]
    [InlineData(2, 1)]
    [InlineData(3, 3)]
    public async Task RepeatedPinnedIntervalsKeepTheRangeAndReserveEveryLogicalExecution(int intervals, int batches)
    {
        const int offset = 37, limit = 1 << 20;
        var fixture = ArchitectureFixture.Rotation();
        byte[] reference = fixture.Program.ToByteArray();
        var weight = fixture.Program.Graph.Initializer.Single(t => t.Name == "matrix");
        byte[] raw = MemoryMarshal.AsBytes(weight.FloatData.ToArray().AsSpan()).ToArray();
        weight.FloatData.Clear();
        weight.DataLocation = TensorProto.Types.DataLocation.External;
        weight.ExternalData.Add(new StringStringEntryProto { Key = "location", Value = "w.bin" });
        weight.ExternalData.Add(new StringStringEntryProto { Key = "offset", Value = "37" });
        var header = fixture.Program.ToByteArray();
        var folder = Directory.CreateTempSubdirectory("InfiniteGPU-PinnedLoop-");
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "model.onnx"), header);
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "w.bin"), [.. new byte[offset], .. raw]);
            using var trace = new Trace(folder.FullName);
            using var hub = new HubClient(trace);
            var package = new OnnxPackageDto(RepositoryFixture.Repository, RepositoryFixture.Revision,
                "model.onnx", header.Length, null, raw.Length + offset);
            var index = await PinnedOnnxPackage.PrepareAsync(hub, package, header, default);
            var spec = new OnnxCompilationDto(limit, intervals + 1, package, limit);
            CompiledOnnxStage[] Compile(long allowed) => Compiler.CompileSource(index.Graph, fixture.Inputs,
                0, null, intervals + 1, default, batches, [new(limit, 1 << 30)],
                spec with { MaxTransferBytes = allowed }, index.Files, allowIterationReuse: true).ToArray();

            var compact = Compile(limit);
            IterationGroupTests.VerifyPlan(compact, intervals + 1);
            Assert.All(compact, stage => Assert.True(stage.ModelBytes.Length < raw.Length));
            Assert.True(compact[1].MaterializedBytes > raw.Length);
            long required = compact.Sum(s => s.MaterializedBytes) * batches;
            var repeated = Compile(required);
            Assert.Equal(compact.Select(s => Convert.ToHexString(s.ModelBytes)),
                repeated.Select(s => Convert.ToHexString(s.ModelBytes)));
            Assert.Throws<InvalidOperationException>(() => Compile(required - 1));
            Assert.Empty(trace.Reads);

            // One materialization of each physical program on this worker.
            // Every alias must reuse the same immutable byte array.
            var programs = new List<CompiledOnnxStage>();
            foreach (var logical in compact)
            {
                var bytes = logical.ProgramIndex is int indexOfProgram
                    ? programs[indexOfProgram].ModelBytes
                    : await PinnedOnnxPackage.ExpandAsync(hub,
                        spec with { MaxStageModelBytes = logical.MaterializedBytes }, logical.ModelBytes, default);
                Assert.Equal(logical.MaterializedBytes, bytes.LongLength);
                programs.Add(logical with { ModelBytes = bytes });
            }
            var expected = fixture.Expected.Single().AsTensor<float>().ToArray();
            var joined = new List<float>();
            for (int batch = 0; batch < batches; ++batch)
            {
                var chunk = batches == 1 ? fixture.Inputs :
                    InferenceTensors.Slice(fixture.Inputs, batch, batches).ToArray();
                var result = Inference.Compare(reference, programs, chunk);
                joined.AddRange(result["result"].AsTensor<float>());
            }
            Assert.Equal(expected, joined);
            Assert.Equal((Start: (long)offset, End: offset + raw.LongLength - 1), Assert.Single(trace.Reads));

            // A second PC must still validate its own range response.
            trace.IgnoreRanges = true;
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => PinnedOnnxPackage.ExpandAsync(hub,
                spec with { MaxStageModelBytes = compact[1].MaterializedBytes }, compact[1].ModelBytes, default));
        }
        finally { folder.Delete(true); }
    }
}
