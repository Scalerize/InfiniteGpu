using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.AttentionFixture;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class AttentionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FourGiBScoreFitsWithoutTransmittingScoresOrReceivingEveryHead(bool manual)
    {
        const int heads = 16, depth = 32, length = 8192, ranks = 4;
        const long limit = 3L << 30;
        var program = SelfAttention(heads, length, depth);
        var devices = Enumerable.Repeat(new StageCapacityDto(limit, 1L << 30), ranks).ToArray();
        var stages = Compiler.CompileSource(program.ToByteArray(), [], limit, null, manual ? ranks : 0,
            default, 1, devices, null, tensorParallel: manual).ToArray();
        AssertHeads(stages, ranks);
        Assert.All(stages, stage => Assert.InRange(stage.EstimatedMemoryBytes, 1, limit));
        long oneActivation = heads * (long)length * depth * sizeof(float);
        Assert.Equal(4 * oneActivation, stages.Sum(stage => stage.TransferBytes));
        Assert.True(stages.Sum(stage => stage.ModelBytes.LongLength) < 32 << 10);
    }

    [Theory]
    [InlineData(1024, 4, 32, true)]
    [InlineData(1024, 2, 32, true)]
    [InlineData(1024, 4, 0, false)]
    [InlineData(1024, 1, 32, false)]
    [InlineData(1024, 4, 3, false)]
    [InlineData(1, 4, 32, false)]
    public void AutomaticPlacementRequiresSavedWorkCapacityAndPermission(int length, int pcs, int runs, bool parallel)
    {
        const long limit = 512L << 20;
        var program = SelfAttention(16, length, 32).ToByteArray();
        var devices = Enumerable.Repeat(new StageCapacityDto(limit, 1L << 30), pcs).ToArray();
        var spec = runs == 0 ? null : new OnnxCompilationDto(32 << 20, 16)
            { MaxAutoMicroBatches = 4, MaxStageRuns = runs };
        var stages = Compiler.CompileSource(program, [], limit, null, 0, default, 1, devices, spec).ToArray();
        if (!parallel) Assert.Single(stages);
        else
        {
            Assert.InRange(stages.Length, 4, Math.Min(runs, pcs + 2));
            AssertHeads(stages, stages.Length - 2);
            var original = Assert.Single(Compiler.CompileSource(program, [], limit, null, 1, default, 1, devices, null));
            Assert.True(stages.Max(s => s.EstimatedMemoryBytes) < original.EstimatedMemoryBytes);
        }
    }

    private static ModelProto SelfAttention(int heads, int length, int depth)
    {
        var program = Model("attention");
        var graph = program.Graph;
        graph.Input.Add(Tensor("q", 1, 1, heads, length, depth));
        graph.Input.Add(Tensor("k", 1, 1, heads, depth, length));
        graph.Input.Add(Tensor("v", 1, 1, heads, length, depth));
        graph.Node.Add(Op("MatMul", ["q", "k"], "dot"));
        graph.Node.Add(Op("Softmax", ["dot"], "normalized"));
        graph.Node.Add(Op("MatMul", ["normalized", "v"], "context"));
        graph.Output.Add(Tensor("context", 1, 1, heads, length, depth));
        return program;
    }

    [Fact]
    public void AutomaticPlacementCannotCombineMemoryAndDiskFromDifferentPcs()
    {
        const long limit = 512L << 20;
        var source = SelfAttention(16, 1024, 32).ToByteArray();
        StageCapacityDto[] devices = [new(limit, 1L << 30), new(8 << 20, 1L << 30), new(limit, 0)];
        var spec = new OnnxCompilationDto(32 << 20, 16) { MaxAutoMicroBatches = 4, MaxStageRuns = 32 };
        Assert.Single(Compiler.CompileSource(source, [], limit, null, 0, default, 1, devices, spec));
    }

    [Fact]
    public void AnAutomaticFanOutCountsThePrefixAndJoinAgainstStageLimits()
    {
        const long limit = 96 << 10;
        var source = SelfAttention(4, 64, 4).ToByteArray();
        var devices = Enumerable.Repeat(new StageCapacityDto(limit, 1L << 30), 4).ToArray();
        var spec = new OnnxCompilationDto(32 << 10, 4);
        var stages = Compiler.CompileSource(source, [], limit, null, 0, default, 1, devices, spec).ToArray();
        Assert.Equal(4, stages.Length);
        AssertHeads(stages, 2);
        Assert.Throws<NotSupportedException>(() => Compiler.CompileSource(source, [], limit, null, 3,
            default, 1, devices, spec, tensorParallel: true).ToArray());
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public void EveryOversizedAttentionRegionMustFitOnePlan(int pcs, bool manual)
    {
        const int heads = 4, length = 64, depth = 4, ranks = 2, limit = 96 << 10;
        var program = SelfAttention(heads, length, depth);
        var graph = program.Graph;
        graph.Node.Add(Op("MatMul", ["context", "k"], "dot2"));
        graph.Node.Add(Op("Softmax", ["dot2"], "normalized2"));
        graph.Node.Add(Op("MatMul", ["normalized2", "v"], "last"));
        graph.Output[0].Name = "last";
        var source = program.ToByteArray();
        var devices = Enumerable.Repeat(new StageCapacityDto(limit, 1L << 30), pcs).ToArray();
        var inputs = graph.Input.Select((input, i) => Input(input.Name,
            Enumerable.Range(0, length * depth * heads).Select(x => MathF.Sin(x * .2f + i)).ToArray(),
            input.Type.TensorType.Shape.Dim.Select(d => (int)d.DimValue).ToArray())).ToArray();
        var plan = Compiler.CompileSource(source, inputs, limit, null, manual ? ranks : 0,
            default, 1, devices, null, tensorParallel: manual).ToArray();
        var branches = plan.Where(s => ModelProto.Parser.ParseFrom(s.ModelBytes).Graph.Node
            .Any(n => n.OpType == "Softmax")).Select(s => s.Index).ToHashSet();
        Assert.Equal(2 * ranks, branches.Count);
        Assert.Equal(2, plan.Count(stage => stage.PredecessorIndices.Count(branches.Contains) == ranks));
        Assert.All(plan, stage => Assert.InRange(stage.EstimatedMemoryBytes, 1, limit));
        Inference.Compare(source, plan, inputs);
    }

    [Theory]
    [InlineData(QkvLayout.Split)]
    [InlineData(QkvLayout.Index)]
    [InlineData(QkvLayout.TransposeThenIndex)]
    public void PackedPinnedProjectionsReadEveryFilterExactlyOnceAfterAReplan(QkvLayout layout)
    {
        var fixture = Create(layout);
        var original = fixture.Program.ToByteArray();
        var weight = fixture.Program.Graph.Initializer.Single(t => t.Name == "w");
        var raw = MemoryMarshal.AsBytes(weight.FloatData.ToArray().AsSpan()).ToArray();
        weight.FloatData.Clear();
        weight.DataLocation = TensorProto.Types.DataLocation.External;
        weight.ExternalData.Add(new StringStringEntryProto { Key = "location", Value = "kernels.bin" });
        weight.ExternalData.Add(new StringStringEntryProto { Key = "offset", Value = "41" });
        const int offset = 41, limit = 1 << 20;
        var header = fixture.Program.ToByteArray();
        var package = new OnnxPackageDto("test/weights", new string('a', 40), "model.onnx",
            header.Length, null, raw.Length + offset);
        var files = new Dictionary<string, long> { ["kernels.bin"] = raw.Length + offset };
        var spec = new OnnxCompilationDto(limit, 16, package, limit);
        for (int batch = 0; batch < 3; batch++)
        {
            int ranks = 4 - batch;
            var stages = Compiler.CompileSource(header, fixture.Inputs, limit, null, ranks, default, 3,
                Devices[..ranks], spec, files, tensorParallel: true, canReplicateInputs: true).ToArray();
            AssertHeads(stages, ranks);
            var reads = new List<(long Offset, long Bytes)>();
            for (int i = 0; i < stages.Length; i++)
            {
                var stage = stages[i];
                var (model, ranges) = PinnedOnnxPackage.Reserve(stage.ModelBytes, checked((int)stage.MaterializedBytes), default);
                foreach (var range in ranges)
                {
                    Assert.Equal("kernels.bin", range.Location);
                    Assert.Equal(range.Run, range.Target.Length);
                    reads.Add((range.Start - offset, range.Run));
                    raw.AsSpan((int)range.Start - offset, range.Run).CopyTo(range.Target.Span);
                }
                stages[i] = stage with { ModelBytes = model };
            }
            Assert.Equal(3 * ranks, reads.Count);
            long position = 0;
            foreach (var read in reads.OrderBy(r => r.Offset))
            {
                Assert.Equal(position, read.Offset);
                position += read.Bytes;
            }
            Assert.Equal(raw.LongLength, position);
            var inputs = InferenceTensors.Slice(fixture.Inputs, batch, 3, stages[0].SliceInputNames).ToArray();
            Inference.Compare(original, stages, inputs);
        }
    }
}
