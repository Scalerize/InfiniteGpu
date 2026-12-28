using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class MarginObjectiveTests
{
    private static byte[] F(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] I(params long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Theory]
    [InlineData(OperationKind.MarginObjective)]
    [InlineData(OperationKind.MarginGradient)]
    [InlineData(OperationKind.MarginTargets)]
    public void CalibrationAndWireAgreeOnTheActualOutputs(OperationKind kind)
    {
        var region = MarginProbe.Build(kind, 11);
        var (input, expected) = MarginProbe.Data(kind, 11, 3);
        var bytes = RegionModel.CompileCpu(region, default);
        var envelope = ModelProto.Parser.ParseFrom(bytes);
        var second = RegionModel.ReadCpu(envelope, bytes, 4096, default);
        RegionPackage.Validate(second, input, default);
        var result = RegionRuntime.ManagedOnly.Execute(second, input, default, default);
        Assert.Equal(expected, Assert.Single(result.Tensors));
        var settings = envelope.Graph.Node[0].Attribute.Single().Ints;
        settings[0] = 3;
        Assert.Throws<InvalidDataException>(() => RegionModel.ReadCpu(envelope, envelope.ToByteArray(), 4096, default));
        Assert.Throws<InvalidDataException>(() => new Region([.. region.Values.Take(region.InputCount)],
            [.. region.Steps], [region.InputCount], region.TensorBytes - 1));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void GradientsMatchIndependentPerturbationsIncludingScalarAndTailLanes(bool multiple, bool squared)
    {
        foreach (int columns in new[] { 3, 17, 69 })
        {
            var labels = multiple ? Enumerable.Repeat(-1L, 2 * columns).ToArray() : [0L, 1L];
            if (multiple)
            {
                labels[0] = 0;
                labels[1] = 0; // A repeated positive contributes twice.
                labels[columns] = 1;
            }
            var membership = new float[2 * columns];
            membership[0] = 1;
            membership[columns + 1] = 1;
            var scores = Enumerable.Range(0, 2 * columns).Select(i => (i % 7 - 3) / 16f).ToArray();
            var weights = Enumerable.Range(1, columns).Select(i => i * .125f).ToArray();
            var matrix = new TensorSpec(ScalarType.Float32, [2, columns]);
            var target = new TensorSpec(ScalarType.Int64, multiple ? [2, columns] : [2]);
            var vector = new TensorSpec(ScalarType.Float32, [columns]);
            var scalar = new TensorSpec(ScalarType.Float32, []);
            var loss = new MarginObjective(OperationKind.MarginObjective, LossReduction.Mean, multiple, !multiple, squared);
            var gradient = new MarginObjective(OperationKind.MarginGradient, LossReduction.Mean, multiple, !multiple, squared);
            float Evaluate()
            {
                byte[] result = new byte[4];
                ManagedArithmetic.Run(loss, multiple ? [matrix, target] : [matrix, target, vector],
                    multiple ? [F(scores), I(labels)] : [F(scores), I(labels), F(weights)], scalar, result, default);
                return BitConverter.ToSingle(result);
            }
            var actual = new byte[matrix.Bytes];
            ManagedArithmetic.Run(gradient, [scalar, matrix, target, multiple ? matrix : vector],
                [F(.75f), F(scores), I(labels), F(multiple ? membership : weights)], matrix, actual, default);
            var values = MemoryMarshal.Cast<byte, float>(actual);
            const float step = 1f / 64;
            for (int i = 0; i < scores.Length; ++i)
            {
                float old = scores[i];
                scores[i] = old - step;
                float low = Evaluate();
                scores[i] = old + step;
                float high = Evaluate();
                scores[i] = old;
                Assert.Equal(.75f * (high - low) / (2 * step), values[i], .000004f);
            }
        }
    }

    [Fact]
    public void RejectsWrongTargetsInactiveMaskChangedAndNonFiniteMargin()
    {
        var matrix = new TensorSpec(ScalarType.Float32, [1, 3]);
        var labels = new TensorSpec(ScalarType.Int64, [1, 3]);
        var criterion = new MarginObjective(OperationKind.MarginGradient, LossReduction.Mean, true);
        byte[] destination = new byte[matrix.Bytes];
        Assert.Throws<InvalidDataException>(() => new MarginObjective(OperationKind.MarginObjective,
            LossReduction.None, margin: float.NaN));
        foreach (var target in new[] { I(-2, 1, -1), I(0, -1, 3), I(1, -1, -1) })
            Assert.Throws<InvalidDataException>(() => ManagedArithmetic.Run(criterion,
                [new(ScalarType.Float32, []), matrix, labels, matrix], [F(1), F(0, 1, -1), target, F(1, 0, 0)],
                matrix, destination, default));
        Assert.Throws<OperationCanceledException>(() => ManagedArithmetic.Run(criterion,
            [new(ScalarType.Float32, []), matrix, labels, matrix], [F(1), F(0, 1, -1), I(0, -1, -1), F(1, 0, 0)],
            matrix, destination, new(true)));
    }
}
