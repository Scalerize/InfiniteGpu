using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SegmentProjectionTests
{
    private static byte[] F(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] I(params long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Fact]
    public void EveryProjectionSurvivesItsTypedCpuRoundTrip()
    {
        var cases = ProbeKind.All().Where(p => SegmentProbe.Supports(p.Operation) || p.SelectionGradient).ToArray();
        Assert.Equal(12, cases.Length);
        foreach (var kind in cases)
        {
            var probe = new CalibrationProbe(kind, 11);
            var (input, expected) = probe.Data(3);
            var bytes = RegionModel.CompileCpu(probe.Program, default);
            var model = ModelProto.Parser.ParseFrom(bytes);
            var program = RegionModel.ReadCpu(model, bytes, probe.Program.TensorBytes, default);
            RegionPackage.Validate(program, input, default);
            Assert.Equal(expected, Assert.Single(RegionRuntime.ManagedOnly.Execute(program, input, default, default).Tensors));
            if (program.Steps[0].Operation is not SegmentReduction) continue;
            var options = model.Graph.Node[0].Attribute.Single().Ints;
            options[4] = 1;
            Assert.Throws<InvalidDataException>(() =>
                RegionModel.ReadCpu(model, model.ToByteArray(), probe.Program.TensorBytes, default));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(17)]
    [InlineData(65)]
    public void BatchedMeanMatchesAnOrderedScalarLoopWithATailAndEmptySegments(int width)
    {
        const int groups = 2, rows = 4;
        var shape = new TensorSpec(ScalarType.Float32, [groups, rows, width]);
        var lengths = new TensorSpec(ScalarType.Int64, [groups, 3]);
        Region plan = new([shape, lengths],
            [new(new SegmentReduction(SegmentMethod.Mean, -2, initial: -1), [0, 1])], [2], 1 << 20);
        var values = Enumerable.Range(0, groups * rows * width).Select(i => (float)((i * 11) % 17 - 8)).ToArray();
        long[] counts = [2, 0, 2, 1, 3, 0];
        var expected = new float[counts.Length * width];
        int offset = 0;
        for (int s = 0; s < counts.Length; ++s)
        {
            for (int i = 0; i < width; ++i)
            {
                float sum = -1;
                for (int row = 0; row < counts[s]; ++row) sum += values[offset + row * width + i];
                expected[s * width + i] = counts[s] == 0 ? -1 : sum / counts[s];
            }
            offset += (int)counts[s] * width;
        }
        byte[] Run(long[] sizes) =>
            Assert.Single(RegionRuntime.ManagedOnly.Execute(plan, [F(values), I(sizes)], default, default).Tensors);
        Assert.Equal(F(expected), Run(counts));
        Assert.Throws<InvalidDataException>(() => Run([2, 0, 1, 1, 3, 0]));
        Assert.Throws<InvalidDataException>(() => Run([2, -1, 3, 1, 3, 0]));
        Assert.Throws<InvalidDataException>(() => Run([2, 0, 2, long.MaxValue, 0, 0]));
    }

    [Fact]
    public void GradientsHandleZerosAndPositiveAndNegativeExtremumTies()
    {
        byte[] Run(SegmentMethod method, float seed, float output, params float[] values)
        {
            TensorSpec scalar = new(ScalarType.Float32, [1]);
            Region program = new([scalar, scalar, new(ScalarType.Float32, [values.Length]), new(ScalarType.Int64, [1])],
                [new(new SegmentReduction(method, gradient: true), [0, 1, 2, 3])], [4], 1 << 16);
            return Assert.Single(RegionRuntime.ManagedOnly.Execute(program,
                [F(seed), F(output), F(values), I(values.Length)], default, default).Tensors);
        }
        Assert.Equal(F(0, 30, 0), Run(SegmentMethod.Product, 5, 0, 3, 0, 2));
        Assert.Equal(F(1, 0, 1), Run(SegmentMethod.Maximum, 2, 4, 4, 3, 4));
        Assert.Equal(F(-2, 0, -2), Run(SegmentMethod.Minimum, -2, 4, 4, 5, 4));
        Assert.Equal(F(1, 0, 1), Run(SegmentMethod.Minimum, 2, float.NaN, float.NaN, 1, float.NaN));
        Assert.Throws<NotSupportedException>(() => Run(SegmentMethod.Product, 1, 0, new float[129]));
    }

    [Fact]
    public void DuplicateIdsNormalizeOnceAndTheBitmapIsBudgeted()
    {
        TensorSpec[] specs = [new(ScalarType.Float32, [3, 2]), new(ScalarType.Int64, [3])];
        Region plan = new(specs, [new(new EmbeddingRenorm(2.5), [0, 1])], [2], 4096);
        Assert.Equal(24 + 24 + 24 + 1, plan.TensorBytes);
        Assert.Throws<InvalidDataException>(() => new Region(specs, plan.Steps, plan.Outputs, plan.TensorBytes - 1));
        byte[] Run(long id) => Assert.Single(RegionRuntime.ManagedOnly.Execute(plan,
            [F(3, 4, 9, 2, 1, 0), I(id, 0, 2)], default, default).Tensors);
        Assert.Equal(F(1.5f, 2, 9, 2, 1, 0), Run(0));
        Assert.Throws<InvalidDataException>(() => Run(3));
        Assert.Throws<InvalidDataException>(() => Run(-1));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(
            AtenOperations.Resolve("embedding_renorm", "")!, specs,
            new(new AtenNumber("max_norm", 1), new AtenNumber("norm_type", 3))));
    }
}
