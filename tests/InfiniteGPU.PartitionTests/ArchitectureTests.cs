using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class ArchitectureTests
{
    [Theory]
    [InlineData("temporal", 1, false)]
    [InlineData("temporal", 3, false)]
    [InlineData("temporal", 2, true)]
    [InlineData("chamfer", 1, false)]
    [InlineData("chamfer", 3, false)]
    [InlineData("chamfer", 2, true)]
    [InlineData("volume", 1, false)]
    [InlineData("volume", 3, false)]
    [InlineData("volume", 2, true)]
    public void UnevenBatchesPreserveAllOutputs(string architecture, int width, bool tensor)
    {
        var fixture = ArchitectureFixture.Create(architecture);
        var model = fixture.Program.ToByteArray();
        const int batches = ArchitectureFixture.Batches;
        var devices = Enumerable.Repeat(new StageCapacityDto(64 << 20, 1L << 30), 3).ToArray();
        var plan = Graphs.Compiler.CompileSource(model, fixture.Inputs, 0, null, width, default, batches,
            devices, null, tensorParallel: tensor, canReplicateInputs: true).ToArray();
        if (tensor) Assert.Contains(plan, stage => stage.PredecessorIndices.Count >= width);
        else Assert.Equal(width, plan.Length);
        Assert.All(plan, stage => Assert.Equal(batches, stage.MicroBatchCount));
        Verify(fixture, model, _ => plan);
    }

    [Theory]
    [InlineData("temporal")]
    [InlineData("volume")]
    public void ReplanningConvolutionsOnlyReadsCurrentFilterRanges(string architecture)
    {
        var fixture = ArchitectureFixture.Create(architecture);
        var program = fixture.Program.Clone();
        var weight = program.Graph.Initializer.Single(t => t.Name == "filters");
        var raw = MemoryMarshal.AsBytes(weight.FloatData.ToArray().AsSpan()).ToArray();
        weight.FloatData.Clear();
        weight.DataLocation = TensorProto.Types.DataLocation.External;
        weight.ExternalData.Add(new StringStringEntryProto { Key = "location", Value = "kernels.bin" });
        weight.ExternalData.Add(new StringStringEntryProto { Key = "offset", Value = "29" });
        const int offset = 29, limit = 2 << 20;
        byte[] header = program.ToByteArray();
        var files = new Dictionary<string, long> { ["kernels.bin"] = raw.Length + offset };
        var package = new OnnxPackageDto("test/weights", new string('b', 40), "model.onnx",
            header.Length, null, raw.Length + offset);
        var spec = new OnnxCompilationDto(limit, 16, package, limit);
        Verify(fixture, fixture.Program.ToByteArray(), batch =>
        {
            int width = batch == 1 ? 2 : 3;
            var devices = Enumerable.Range(1, width).Select(rank => new StageCapacityDto(rank * limit, 1 << 30)).ToArray();
            var plan = Graphs.Compiler.CompileSource(header, fixture.Inputs, 0, null, width, default,
                ArchitectureFixture.Batches, devices, spec, files, tensorParallel: true, canReplicateInputs: true).ToArray();
            Assert.Contains(plan, stage => stage.PredecessorIndices.Count == width);
            int consumed = 0, fragments = 0;
            for (int i = 0; i < plan.Length; i++)
            {
                var stage = plan[i];
                var (expanded, ranges) = PinnedOnnxPackage.Reserve(stage.ModelBytes, checked((int)stage.MaterializedBytes), default);
                foreach (var range in ranges)
                {
                    Assert.Equal("kernels.bin", range.Location);
                    Assert.Equal(offset + consumed, range.Start);
                    Assert.Equal(range.Run, range.Target.Length);
                    Assert.InRange(range.Run, 1, raw.Length - consumed);
                    raw.AsSpan(consumed, range.Run).CopyTo(range.Target.Span);
                    consumed += range.Run;
                    fragments++;
                }
                plan[i] = stage with { ModelBytes = expanded };
            }
            Assert.Equal(width, fragments);
            Assert.Equal(raw.Length, consumed);
            return plan;
        });
    }

    private static void Verify(ArchitectureFixture fixture, byte[] model, Func<int, CompiledOnnxStage[]> stages)
    {
        const int batches = ArchitectureFixture.Batches;
        var collected = fixture.Expected.ToDictionary(output => output.Name, _ => new List<float>());
        for (int i = 0; i < batches; i++)
        {
            var plan = stages(i);
            var inputs = InferenceTensors.Slice(fixture.Inputs, i, batches, plan[0].SliceInputNames).ToArray();
            foreach (var shared in fixture.Inputs.Where(input => input.Name == "mask"))
                Assert.Same(shared, inputs.Single(input => input.Name == shared.Name));
            var results = Inference.Compare(model, plan, inputs);
            foreach (var (name, value) in results)
                collected[name].AddRange(value.AsTensor<float>());
        }
        foreach (var output in fixture.Expected)
        {
            var reference = output.AsTensor<float>();
            var actual = collected[output.Name];
            Assert.Equal(reference.Length, actual.Count);
            for (int i = 0; i < actual.Count; i++)
                Assert.InRange(Math.Abs(actual[i] - reference.GetValue(i)), 0f, 1e-6f);
        }
    }
}
