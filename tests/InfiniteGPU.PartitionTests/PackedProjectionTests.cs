using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class PackedProjectionTests
{
    private static CompiledOnnxStage[] Compile(FourBitFixture fixture, int ranks, int batches = 1,
        long memory = 64L << 20) => Compiler.CompileSource(fixture.Model.ToByteArray(), fixture.Inputs,
            0, null, ranks, default, batches, Enumerable.Repeat(new StageCapacityDto(memory, 1L << 30), 4).ToArray(),
            new OnnxCompilationDto(32 << 20, 32) { MaxStageRuns = 32 }, tensorParallel: ranks > 1).ToArray();

    [Theory]
    [InlineData(2, 64, 7, 16, true, true, 2)]
    [InlineData(3, 37, 11, 32, false, false, 2)]
    [InlineData(4, 80, 9, 16, true, true, 2)]
    [InlineData(3, 97, 13, 32, false, true, 1)]
    [InlineData(4, 96, 17, 16, true, false, 1)]
    [InlineData(3, 64, 7, 16, false, false, 0)]
    [InlineData(2, 73, 17, 32, true, true, 0)]
    public void ReassemblesUnevenColumnsAndRowsWithAllBlockTables(int ranks, int k, int columns,
        int block, bool flat, bool bias, int zeros)
    {
        var fixture = FourBitFixture.Create(k, columns, block, flat, bias, zeros);
        var original = fixture.Model.ToByteArray();
        const int batches = 3;
        var stages = Compile(fixture, ranks, batches);
        Assert.Equal(original, fixture.Model.ToByteArray());
        Assert.Equal(ranks + 1, stages.Length);
        Assert.Equal(Enumerable.Range(0, ranks), stages[^1].PredecessorIndices);
        var programs = stages.Select(stage => ModelProto.Parser.ParseFrom(stage.ModelBytes).Graph).ToArray();
        var join = Assert.Single(programs[^1].Node);
        Assert.Equal(("", "Concat"), (join.Domain, join.OpType));
        Assert.Empty(programs[^1].Initializer);
        int start = 0;
        foreach (var graph in programs[..ranks])
        {
            var op = Assert.Single(graph.Node);
            Assert.Equal(("com.microsoft", "MatMulNBits"), (op.Domain, op.OpType));
            int width = (int)op.Attribute.Single(a => a.Name == "N").I;
            Assert.InRange(width, 1, columns - start);
            Assert.Equal(fixture.Model.Graph.Initializer.Count, graph.Initializer.Count);
            for (int i = 1; i < op.Input.Count; ++i)
            {
                if (op.Input[i].Length == 0) continue;
                var source = fixture.Model.Graph.Initializer.Single(t => t.Name == fixture.Model.Graph.Node[0].Input[i]);
                var shard = graph.Initializer.Single(t => t.Name == op.Input[i]);
                int stride = source.RawData.Length / columns;
                Assert.Equal(source.DataType, shard.DataType);
                Assert.Equal(source.Dims[0] / columns * width, shard.Dims[0]);
                Assert.Equal(source.Dims.Skip(1), shard.Dims.Skip(1));
                Assert.True(source.RawData.Span.Slice(start * stride, width * stride).SequenceEqual(shard.RawData.Span));
            }
            start += width;
        }
        Assert.Equal(columns, start);
        var expected = Inference.Run(original, fixture.Inputs)["y"].AsTensor<float>().ToArray();
        var actual = new List<float>();
        for (int i = 0; i < batches; i++)
        {
            var inputs = InferenceTensors.Slice(fixture.Inputs, i, batches).ToArray();
            actual.AddRange(Inference.Compare(original, stages, inputs)["y"].AsTensor<float>());
        }
        Assert.Equal(expected.Length, actual.Count);
        for (int i = 0; i < actual.Count; i++) Assert.InRange(Math.Abs(expected[i] - actual[i]), 0, 1e-5f);
    }

    [Fact]
    public void AutomaticPlacementAccountsForTheFullLocalUnpackingWorkspace()
    {
        const int k = 2048, channels = 67;
        var fixture = FourBitFixture.Create(k, channels, block: 128);
        var whole = Assert.Single(Compile(fixture, 1));
        var columns = Compile(fixture, 3);
        long limit = columns.Max(stage => stage.EstimatedMemoryBytes);
        Assert.True(whole.EstimatedMemoryBytes > limit);
        Assert.True(limit >= (long)k * ((channels + 2) / 3) * sizeof(float));
        var automatic = Compile(fixture, 0, memory: limit);
        Assert.True(automatic.Length >= 4);
        Assert.All(automatic, stage => Assert.True(stage.EstimatedMemoryBytes <= limit));
        Inference.Compare(fixture.Model.ToByteArray(), automatic, fixture.Inputs);
        Assert.Throws<NotSupportedException>(() => Compile(fixture, 2, memory: k * (channels / 2) * sizeof(float)));
    }

    [Theory]
    [InlineData(13)]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(26)]
    public void DividesThePackedOperandAcrossCompatibleStandardOpsets(long opset)
    {
        var fixture = FourBitFixture.Create(512, 7, 16, false, false, 0);
        fixture.Model.OpsetImport[0].Version = opset;
        var program = Compile(fixture, 2, 3).Select(stage => ModelProto.Parser.ParseFrom(stage.ModelBytes)).ToArray();
        Assert.Equal(3, program.Length);
        Assert.All(program, model => Assert.Equal(opset, model.OpsetImport.Single(v => v.Domain.Length == 0).Version));
        Assert.Equal("Concat", Assert.Single(program[^1].Graph.Node).OpType);
        var source = fixture.Model.Graph;
        var expected = source.Initializer.Single(t => t.Name == source.Node[0].Input[1]);
        var packed = program[..2].Select(model =>
        {
            var op = Assert.Single(model.Graph.Node);
            Assert.Equal("MatMulNBits", op.OpType);
            return model.Graph.Initializer.Single(v => v.Name == op.Input[1]);
        }).ToArray();
        Assert.Equal(expected.Dims[0], packed.Sum(p => p.Dims[0]));
        Assert.Equal(expected.RawData.ToByteArray(), packed.SelectMany(p => p.RawData).ToArray());
    }

    [Theory]
    [InlineData("prior-concat")]
    [InlineData("unknown-opset")]
    [InlineData("dynamic-precision")]
    [InlineData("index")]
    [InlineData("unrecognized")]
    [InlineData("version")]
    [InlineData("live")]
    public void AbsentOrIncompatiblePackedContractCannotUseAColumnPlan(string change)
    {
        var fixture = FourBitFixture.Create();
        var graph = fixture.Model.Graph;
        var op = graph.Node[0];
        switch (change)
        {
            case "dynamic-precision": op.Attribute.Single(a => a.Name == "accuracy_level").I = 4; break;
            case "version": fixture.Model.OpsetImport[1].Version = 2; break;
            case "prior-concat": fixture.Model.OpsetImport[0].Version = 12; break;
            case "unknown-opset": fixture.Model.OpsetImport[0].Version = 9999; break;
            case "unrecognized":
                op.Attribute[4].Name = "alternate";
                break;
            case "index":
                op.Input[4] = "g_idx";
                graph.Initializer.Add(new TensorProto
                {
                    Name = "g_idx", DataType = 6, Dims = { 80 },
                    Int32Data = { Enumerable.Range(0, 80).Select(i => i / 16) }
                });
                break;
            case "live":
                graph.Initializer.RemoveAt(1);
                graph.Input.Add(Tensor("scales", 1, 55));
                fixture = fixture with { Inputs = [.. fixture.Inputs, Input("scales", new float[55], 55)] };
                break;
        }
        Assert.Throws<NotSupportedException>(() => Compile(fixture, 2));
    }
}
