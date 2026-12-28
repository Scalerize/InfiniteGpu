using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ProbabilityTests
{
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Fact]
    public void ClampedLogarithmsAndCotangentsRespectEndpointAndNormalizationRules()
    {
        foreach (int length in new[] {1, 7, 8, 15, 16, 17, 33, 257})
        foreach (var mode in Enum.GetValues<LossReduction>())
        foreach (bool weighted in new[] {false, true})
        {
            float[] samples = [0, 1, .5f, 1e-14f, 1e-8f, .875f, .375f, .625f];
            var p = Enumerable.Range(0, length).Select(i => samples[i % samples.Length]).ToArray();
            var y = Enumerable.Range(0, length).Select(i => i % 2 == 0 ? 1f : 0f).ToArray();
            var w = Enumerable.Range(0, length).Select(i => weighted ? i % 3 + .5f : 1f).ToArray();
            var upstream = mode == LossReduction.None ? w : [1f];
            var shape = new TensorSpec(ScalarType.Float32, [length]);
            TensorSpec output = mode == LossReduction.None ? shape : new(ScalarType.Float32, []);
            var inputs = weighted ? new[] {shape, shape, shape} : [shape, shape];
            ReadOnlyMemory<byte>[] data = weighted ? [Bytes(p), Bytes(y), Bytes(w)] : [Bytes(p), Bytes(y)];
            var values = new byte[output.Bytes];
            var gradient = new byte[shape.Bytes];
            ManagedArithmetic.Run(new ProbabilityLoss(OperationKind.BinaryProbabilityLoss, mode, weighted),
                inputs, data, output, values, default);
            ManagedArithmetic.Run(new ProbabilityLoss(OperationKind.BinaryProbabilityGradient, mode, weighted),
                [output, ..inputs], [Bytes(upstream), ..data], shape, gradient, default);
            var expected = new double[output.Bytes / 4];
            for (int i = 0; i < length; ++i)
            {
                // -log(1-p) = 2 atanh(p/(2-p)). This form keeps tiny probabilities
                // independent of the production series and the rounding of 1-p.
                double loss = y[i] == 1 ? -Math.Log(p[i]) : 2 * Math.Atanh(p[i] / (2d - p[i]));
                expected[mode == LossReduction.None ? i : 0] += w[i] * Math.Min(100, loss);
                double derivative = upstream[mode == LossReduction.None ? i : 0] * ((double)p[i] - y[i]) *
                    w[i] / Math.Max(1e-12, (1d - p[i]) * p[i]);
                if (mode == LossReduction.Mean) derivative /= length;
                Close(derivative, MemoryMarshal.Cast<byte, float>(gradient)[i]);
            }
            if (mode == LossReduction.Mean) expected[0] /= length;
            for (int i = 0; i < expected.Length; ++i) Close(expected[i], MemoryMarshal.Cast<byte, float>(values)[i]);
        }

        static void Close(double want, float got) =>
            Assert.True(Math.Abs(want - got) <= 5e-7 * Math.Max(1e-20, Math.Abs(want)), $"Expected {want:R}, observed {got:R}.");
    }

    [Fact]
    public void InvalidInputsNeverWriteAPartialLossOrAcceptShapeMismatches()
    {
        var shape = new TensorSpec(ScalarType.Float32, [41]);
        var valid = Bytes(new float[41]);
        var op = new ProbabilityLoss(OperationKind.BinaryProbabilityLoss, LossReduction.None);
        foreach (var invalid in new[] {float.NaN, float.PositiveInfinity, -.01f, 1.01f})
        foreach (int index in new[] {0, 40})
        {
            var probabilities = new float[41];
            probabilities[index] = invalid;
            byte[] dst = Enumerable.Repeat((byte)31, shape.Bytes).ToArray();
            Assert.Throws<InvalidDataException>(() =>
                ManagedArithmetic.Run(op, [shape, shape], [Bytes(probabilities), valid], shape, dst, default));
            Assert.Throws<InvalidDataException>(() =>
                ManagedArithmetic.Run(op, [shape, shape], [valid, Bytes(probabilities)], shape, dst, default));
            Assert.All(dst, x => Assert.Equal(31, x));
        }
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [shape, new(ScalarType.Float32, [1, 41])]));
        Assert.Throws<InvalidDataException>(() => new ProbabilityLoss(OperationKind.BinaryLogitsLoss, LossReduction.None));
    }

    [Fact]
    public void NewNumericalProjectionsExecuteThroughCommonBoundedRegions()
    {
        foreach (var op in Enum.GetValues<OperationKind>().Where(ObjectiveProbe.Supports))
        {
            var probe = ObjectiveProbe.Build(op, 15);
            var (input, expected) = ObjectiveProbe.Data(probe, 123);
            var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
            var result = runtime.Execute(probe, input, new(Processor.Cpu, false), default);
            if (ProbabilityLoss.Supports(op))
            {
                var wire = RegionModel.CompileCpu(probe, default);
                var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, probe.TensorBytes, default);
                RegionPackage.Validate(restored, input, default);
                var remote = RegionRuntime.ManagedOnly.Execute(restored, input, default, default);
                Assert.Equal(result.Tensors[0], remote.Tensors[0]);
            }
            var measured = MemoryMarshal.Cast<byte, float>(Assert.Single(result.Tensors));
            var oracle = MemoryMarshal.Cast<byte, float>(expected);
            Assert.Equal(oracle.Length, measured.Length);
            for (int i = 0; i < measured.Length; ++i) Assert.InRange(Math.Abs(measured[i] - oracle[i]), 0, 2e-6f);
            Assert.Throws<InvalidDataException>(() => new Region(probe.Values.Take(probe.InputCount).ToArray(),
                [probe.Steps[0]], [probe.InputCount], probe.TensorBytes - 1));
        }
    }

    [Fact]
    public void DropoutMaskRequiresExplicitEvaluationWithoutRandomness()
    {
        var schema = AtenOperations.Resolve("native_dropout", "")!;
        foreach (bool? train in new bool?[] {null, true})
        foreach (int output in new[] { 0, 1 })
        {
            AtenArgument mode = train.HasValue ? new AtenFlag("train", train.Value) : new AtenNone("train");
            Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(schema,
                [new(ScalarType.Float32, [3])], new(new AtenNumber("p", .25), mode), true, output));
        }
    }
}
