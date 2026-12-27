using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;
using static InfiniteGPU.PartitionTests.RecurrentRowTests;

namespace InfiniteGPU.PartitionTests;

public sealed class IterationGroupTests
{
    internal static CompiledOnnxStage[] Compile(byte[] graph, NamedOnnxValue[] feeds, int count,
        int batches = 1, IReadOnlyList<StageCapacityDto>? offers = null, long target = 1 << 28,
        bool granted = true, OnnxCompilationDto? limits = null) =>
        Compiler.CompileSource(graph, feeds, target, null, count, default, batches, offers, limits,
            allowIterationReuse: granted).ToArray();

    internal static void VerifyPlan(CompiledOnnxStage[] stages, int count)
    {
        Assert.Equal(count, stages.Length);
        Assert.Null(stages[0].ProgramIndex);
        Assert.Null(stages[1].ProgramIndex);
        Assert.Equal(new[] { 0 }, stages[1].PredecessorIndices);
        var body = stages[1];
        Assert.True(body.OutputNames.Count >= 3);
        Assert.All(body.InputNames.Take(body.OutputNames.Count), name => Assert.Contains(name, stages[0].OutputNames));
        var repeat = body.OutputNames.Concat(body.InputNames.Skip(body.OutputNames.Count)).ToArray();
        for (int i = 2; i < count; ++i)
        {
            var next = stages[i];
            Assert.Equal(1, next.ProgramIndex);
            Assert.Same(body.ModelBytes, next.ModelBytes);
            Assert.Equal(body.EstimatedMemoryBytes, next.EstimatedMemoryBytes);
            Assert.Equal(body.MaterializedBytes, next.MaterializedBytes);
            Assert.Equal(body.OutputNames, next.OutputNames);
            Assert.Equal(repeat, next.InputNames);
            Assert.Equal(i - 1, next.PredecessorIndices[^1]);
            Assert.Equal(i == count - 1, next.IsTerminal);
        }
    }

    [Theory]
    [InlineData(7, 3)]
    [InlineData(7, 5)]
    [InlineData(6, 4)]
    [InlineData(4, 5)]
    [InlineData(127, 6)]
    public void AbsolutePositionsAndEarlyExitsSurviveUnevenIntervals(int iterations, int count)
    {
        var source = RecurrentStopTests.Decoder(iterations).ToByteArray();
        long[] stops = [1, iterations - 2, 2, iterations - 1, iterations + 2];
        NamedOnnxValue[] Feed(int offset, int rows) => [Input("limit", stops[offset..(offset + rows)], rows)];
        var stages = Compile(source, Feed(0, 5), count, 3);
        VerifyPlan(stages, count);
        var all = new List<long>();
        foreach ((int offset, int size) in Ranges())
        {
            long last = stops[offset..(offset + size)].Max();
            var states = new List<long>();
            var result = Inference.Compare(source, stages, Feed(offset, size), worker: (stage, feeds) =>
            {
                var outputs = Inference.Run(stage.ModelBytes, feeds);
                if (stage.Index > 0) states.Add(outputs[stage.OutputNames[^2]].AsTensor<long>().GetValue(0));
                return outputs.ToDictionary(p => p.Key, p => Inference.WireRoundTrip(p.Value));
            });
            all.AddRange(result["ids"].AsTensor<long>());
            int groups = count - 1;
            var expected = Enumerable.Range(1, groups).Select(i =>
                Math.Min(last, i * (iterations / groups) + Math.Min(i, iterations % groups)));
            Assert.Equal(expected, states);
        }
        var whole = Inference.Run(source, Feed(0, 5));
        Assert.Equal(whole["ids"].AsTensor<long>().ToArray(), all);
    }

    [Fact]
    public void UnusedSequenceIndexCannotHideTheTerminalLoop()
    {
        var model = Counter(7);
        var unused = Op("Constant", [], "former_sequence_position");
        unused.Attribute.Add(new AttributeProto { Name = "value", Type = AttributeProto.Types.AttributeType.Tensor,
            T = Integers("former_position", [], 2) });
        model.Graph.Node.Insert(0, unused);
        var feeds = new[] { Input("x", Enumerable.Range(-4, 10).Select(n => (float)n).ToArray(), 5, 2) };
        var source = model.ToByteArray();
        var stages = Compile(source, feeds, 3);
        VerifyPlan(stages, 3);
        Inference.Compare(source, stages, feeds);
    }

    [Fact]
    public void EveryGroupReadsTheSameCapturedActivationAndThePreviousState()
    {
        var source = Counter(7).ToByteArray();
        var feeds = new[] { Input("x", Enumerable.Range(-4, 10).Select(n => (float)n).ToArray(), 5, 2) };
        var stages = Compile(source, feeds, 4);
        VerifyPlan(stages, 4);
        Assert.All(stages.Skip(1), s => Assert.Contains("inc", s.InputNames));
        Assert.Equal([0, 2], stages[3].PredecessorIndices.ToArray());
        Inference.Compare(source, stages, feeds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImmutableMatrixAppearsInOnePhysicalProgram(bool start)
    {
        var fixture = ArchitectureFixture.Rotation(start, invariant: false, steps: 5);
        var source = fixture.Program.ToByteArray();
        var feeds = fixture.Inputs;
        var stages = Compile(source, feeds, 4);
        VerifyPlan(stages, 4);
        var owners = stages.Where(s => s.ProgramIndex == null).Select(s => ModelProto.Parser.ParseFrom(s.ModelBytes)).ToArray();
        Assert.Equal(2, owners.Length);
        Assert.Single(owners.SelectMany(m => m.Graph.Initializer), w => w.Name == "matrix");
        Assert.DoesNotContain(stages[0].OutputNames, name => name == "matrix");
        var result = Inference.Compare(source, stages, feeds);
        Assert.Equal(fixture.Expected.Single().AsTensor<float>().ToArray(), result["result"].AsTensor<float>().ToArray());
    }

    [Fact]
    public void ReuseIsGrantedPerRequestAndHonorsBothMemoryAndDisk()
    {
        var fixture = ArchitectureFixture.Rotation(invariant: false, steps: 5);
        var source = fixture.Program.ToByteArray();
        var feeds = fixture.Inputs;
        var stages = Compile(source, feeds, 4);
        long wire = stages.Max(s => s.MaterializedBytes);
        long peak = stages.Max(s => s.EstimatedMemoryBytes);
        long disk = StageCapacityDto.RequiredDisk(wire);
        VerifyPlan(Compile(source, feeds, 4, offers: [new(peak, disk)]), 4);
        Assert.Throws<InvalidOperationException>(() => Compile(source, feeds, 4, granted: false));
        Assert.Throws<InvalidOperationException>(() => Compile(source, feeds, 7));
        Assert.Throws<InvalidOperationException>(() => Compile(source, feeds, 4, limits: new(wire - 1, 4)));
        Assert.Throws<InvalidOperationException>(() => Compile(source, feeds, 4, limits: new(wire, 3)));
        Assert.Throws<InvalidOperationException>(() => Compile(source, feeds, 4, offers:
            [new(peak, disk - 1), new(peak - 1, disk)]));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void InvariantAndAbsoluteIndexSurviveTwoIndependentRemainders(int count)
    {
        var fixture = ArchitectureFixture.Rotation();
        var source = fixture.Program.ToByteArray();
        const int rows = ArchitectureFixture.Rows, batches = ArchitectureFixture.Batches;
        var stages = Compile(source, fixture.Inputs, count, batches);
        VerifyPlan(stages, count);
        var input = fixture.Inputs.Single().AsTensor<float>().ToArray();
        var expected = fixture.Expected.Single().AsTensor<float>().ToArray();
        var actual = new List<float>();
        for (int batch = 0; batch < batches; ++batch)
        {
            var range = TrainingShardPlanner.ComputeRange(rows, batch, batches);
            int start = range.Offset * 128;
            var feeds = new[] { Input("x", input[start..(start + 128 * range.Count)], range.Count, 128) };
            actual.AddRange(Inference.Compare(source, stages, feeds)["result"].AsTensor<float>());
        }
        Assert.Equal(expected, actual);
    }
}
