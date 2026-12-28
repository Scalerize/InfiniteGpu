using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class EmbeddingBagTests(ITestOutputHelper log)
{
    private static byte[] Raw(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Coordinates(params long[] indices) => MemoryMarshal.AsBytes(indices.AsSpan()).ToArray();
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static readonly TensorSpec Table = new(ScalarType.Float32, [4, 2]);
    private static readonly TensorSpec Tokens = new(ScalarType.Int64, [6]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RepeatedAndTrailingOffsetsRetainEmptyBagsAndIndices(bool includeLast)
    {
        TensorSpec[] shapes = [Table, Tokens, new(ScalarType.Int64, [includeLast ? 6 : 5])];
        byte[][] data = [Raw(4, -3, 5, 6, 8, 2, 1, 0), Coordinates(1, 3, 2, 1, 1, 0),
            includeLast ? Coordinates(0, 0, 2, 4, 6, 6) : Coordinates(0, 0, 2, 4, 6)];
        byte[][] expected = [Raw(0, 0, 3, 3, 6.5f, 4, 4.5f, 1.5f, 0, 0), Coordinates(1, 1, 2, 2, 3, 3),
            Coordinates(0, 2, 2, 2, 0), Coordinates(0, 2, 2, 2, 0)];
        RegionStep[] projections = [.. Enumerable.Range(0, 4)
            .Select(i => new RegionStep(new EmbeddingBag(includeLast, i), [0, 1, 2]))];
        Region Build(long budget) => new(shapes, projections, [3, 4, 5, 6], budget);
        Region combined = Build(4096);
        var actual = Cpu.Execute(combined, data, default, default).Tensors;
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(combined, default)).Graph;
        Assert.Single(graph.Node, n => n.OpType == "CumSum");
        Assert.Single(graph.Node, n => n.OpType == "Gather");
        var layout = new EmbeddingBagLayout((EmbeddingBag)projections[0].Operation, shapes[0], shapes[1], shapes[2]);
        Assert.Equal(layout.Work, RegionWork.Estimate(combined));
        Assert.Equal(layout.Workspace + combined.Values.Sum(v => v.Bytes), combined.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(combined.TensorBytes - 1));
        for (int port = 0; port < projections.Length; ++port)
        {
            var lone = new Region(shapes, [projections[port]], [3], 4096);
            Assert.Equal(expected[port], actual[port]);
            Assert.Equal(expected[port], Assert.Single(Cpu.Execute(lone, data, default, default).Tensors));
        }
        var subset = new Region(shapes, [projections[1], projections[2]], [3, 4], 4096);
        var part = Cpu.Execute(subset, data, default, default).Tensors;
        Assert.Equal(expected[1], part[0]);
        Assert.Equal(expected[2], part[1]);
        StrictGpuOracle.VerifyIfRequested(log, combined, data, expected);
    }

    [Fact]
    public void ExplicitDenseAdjointMatchesBothSidesOfEachWeightPerturbation()
    {
        var offsets = new TensorSpec(ScalarType.Int64, [6]);
        RegionStep[] projections = [.. Enumerable.Range(0, 4)
            .Select(i => new RegionStep(new EmbeddingBag(true, i), [0, 1, 2]))];
        var forward = new Region([Table, Tokens, offsets], projections, [3, 4, 5, 6], 4096);
        float[] weights = [4, -3, 5, 6, 8, 2, 1, 0];
        float[] seed = [2, -3, -4, 5, 6, -7, 8, 9, 10, 11];
        byte[] ids = Coordinates(1, 3, 2, 1, 1, 0), starts = Coordinates(0, 0, 2, 4, 6, 6);
        using var session = OrtRegionBackend.Cpu(1).Compile(forward, default);
        var saved = session.Run([Raw(weights), ids, starts], default);
        var backward = new Region([forward.Values[3], Tokens, offsets, Tokens, forward.Values[5], forward.Values[6]],
            [new(new EmbeddingBagAdjoint(4, true), [0, 1, 2, 3, 4, 5])], [6], 4096);
        byte[][] data = [Raw(seed), ids, starts, saved[1], saved[2], saved[3]];
        var derivative = Assert.Single(Cpu.Execute(backward, data, default, default).Tensors);
        var values = MemoryMarshal.Cast<byte, float>(derivative);
        Assert.Equal(weights.Length, values.Length);
        const float h = .0625f;
        for (int i = 0; i < weights.Length; ++i)
        {
            double change = Objective(i, h) - Objective(i, -h);
            Assert.Equal(change / (2 * h), (double)values[i]);
        }

        double Objective(int index, float delta)
        {
            var sample = weights.ToArray();
            sample[index] += delta;
            var result = session.Run([Raw(sample), ids, starts], default);
            var components = MemoryMarshal.Cast<byte, float>(result[0]);
            double sum = 0;
            for (int i = 0; i < components.Length; ++i) sum += seed[i] * components[i];
            return sum;
        }
    }

    [Fact]
    public void MeanAdjointAccumulatesDuplicatesWithoutReadingAnEmptyBag()
    {
        var counts = new TensorSpec(ScalarType.Int64, [3]);
        var slope = new TensorSpec(ScalarType.Float32, [3, 2]);
        var op = new EmbeddingBagAdjoint(4);
        Region Build(long budget) => new([slope, Tokens, Tokens, counts, counts],
            [new(op, [0, 1, 2, 3, 4])], [5], budget);
        var region = Build(4096);
        byte[] g = Raw(8, 4, float.NaN, float.NaN, 12, 8);
        byte[] ids = Coordinates(3, 2, 1, 2, 1, 1), owners = Coordinates(0, 0, 2, 2, 2, 2);
        byte[] sizes = Coordinates(2, 0, 4);
        byte[][] data = [g, ids, owners, sizes, sizes];
        byte[] expected = Raw(0, 0, 9, 6, 7, 4, 4, 2);
        Assert.Equal(expected, Assert.Single(Cpu.Execute(region, data, default, default).Tensors));
        Assert.Throws<InvalidDataException>(() => Build(region.TensorBytes - 1));
        foreach (var invalid in new[] { Coordinates(1, 1, 4), Coordinates(2, 0, 3), Coordinates(2, 0) })
        {
            Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs([g, ids, owners, invalid, sizes], default));
            Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs([g, ids, owners, sizes, invalid], default));
        }
        Assert.Throws<InvalidDataException>(() =>
            region.ValidateIndexedInputs([g, ids, Coordinates(0, 2, 0, 2, 2, 2), sizes, sizes], default));
        Assert.Throws<InvalidDataException>(() =>
            region.ValidateIndexedInputs([g, ids, Coordinates(0, 0, 2, 2, 2, 3), sizes, sizes], default));
        var schema = AtenOperations.Resolve("_embedding_bag_backward", "")!;
        foreach (var unsupported in new[] { new AtenFlag("sparse", true), new AtenFlag("scale_grad_by_freq", true) })
            Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(schema,
                [slope, Tokens, counts, Tokens, counts, counts], new(new AtenInteger("num_weights", 4),
                    new AtenInteger("mode", 1), new AtenFlag("sparse", unsupported.Name == "sparse"),
                    new AtenFlag("scale_grad_by_freq", unsupported.Name == "scale_grad_by_freq"))));
        var withOffsets = new Region([slope, Tokens, new(ScalarType.Int64, [4]), Tokens, counts, counts],
            [new(new EmbeddingBagAdjoint(4, true), [0, 1, 2, 3, 4, 5])], [6], 4096);
        Assert.Equal(expected, Assert.Single(Cpu.Execute(withOffsets,
            [g, ids, Coordinates(0, 2, 2, 6), owners, sizes, sizes], default, default).Tensors));
        Assert.Throws<InvalidDataException>(() =>
            withOffsets.ValidateIndexedInputs([g, ids, Coordinates(0, 2, 2, 5), owners, sizes, sizes], default));
        StrictGpuOracle.VerifyIfRequested(log, region, data, [expected]);
    }

    [Fact]
    public void SampleAdjointSelectsTheCorrectBagForEveryOccurrence()
    {
        var op = new EmbeddingBagAdjoint(null);
        var region = new Region([new(ScalarType.Float32, [2, 2]), Table, Tokens, new(ScalarType.Int64, [2]), Tokens],
            [new(op, [0, 1, 2, 3, 4])], [5], 4096);
        byte[][] data = [Raw(1, 2, -1, 3), Raw(1, 2, 5, 6, 2, -4, 3, 0),
            Coordinates(0, 1, 2, 1, 1, 3), Coordinates(0, 3), Coordinates(0, 0, 0, 1, 1, 1)];
        byte[] expected = Raw(5, 17, -6, 13, 13, -3);
        Assert.Equal(expected, Assert.Single(Cpu.Execute(region, data, default, default).Tensors));
        Assert.Throws<InvalidDataException>(() =>
            region.ValidateIndexedInputs([data[0], data[1], data[2], data[3], Coordinates(0, 0, 1, 1, -1, 1)], default));
        Assert.Throws<InvalidDataException>(() =>
            region.ValidateIndexedInputs([data[0], data[1], data[2], Coordinates(0, 2), data[4]], default));
        StrictGpuOracle.VerifyIfRequested(log, region, data, [expected]);
    }

    [Fact]
    public void UnsupportedModesAmbiguousInputsAndOutOfBoundsCoordinatesFailBeforeDispatch()
    {
        TensorSpec[] inputs = [Table, Tokens, new(ScalarType.Int64, [3])];
        var schema = AtenOperations.Resolve("_embedding_bag", "")!;
        var mode = new AtenInteger("mode", 1);
        foreach (var options in new AtenArguments[] { new(), new(new AtenInteger("mode", 2)),
            new(mode, new AtenFlag("sparse", true)), new(mode, new AtenFlag("scale_grad_by_freq", true)),
            new(mode, new AtenInteger("padding_idx", 0)) })
            Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(schema, inputs, options));
        Assert.Throws<NotSupportedException>(() =>
            AtenOperations.BindCall(schema, [.. inputs, new(ScalarType.Float32, [6])], new(mode)));
        Assert.Throws<InvalidDataException>(() => new EmbeddingBag(false, 4));
        var bag = new EmbeddingBag(true, 0);
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(bag, [Table, Tokens, new(ScalarType.Int64, [1])]));
        var region = new Region(inputs, [new(bag, [0, 1, 2])], [3], 4096);
        byte[] weights = new byte[Table.Bytes], tokens = Coordinates(0, 0, 1, 2, 3, 2), offsets = Coordinates(0, 2, 6);
        foreach (var invalid in new[] { Coordinates(1, 2, 6), Coordinates(0, -1, 6), Coordinates(0, 7, 6),
            Coordinates(0, 3, 5), Coordinates(0, 1) })
            Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs([weights, tokens, invalid], default));
        foreach (var invalid in new[] { Coordinates(0, 1, 2, 3, -1, 0), Coordinates(4, 1, 2, 3, 0, 0) })
            Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs([weights, invalid, offsets], default));
        Assert.Throws<OperationCanceledException>(() => region.ValidateIndexedInputs([weights, tokens, offsets], new(true)));
        Assert.Throws<NotSupportedException>(() => new Region(inputs,
            [new(new TensorOperation(OperationKind.Identity), [1]), new(bag, [0, 3, 2])], [4], 4096));
    }
}
