using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class AdditionalDerivativeTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static byte[] Raw(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Fact]
    public void GateAndBothRectifierPhasesUseDistinctCalibrationCases()
    {
        var probes = ProbeKind.All().Where(p => p.Operation is OperationKind.GluGradientTangent or
            OperationKind.RReluGradient).ToArray();
        Assert.Equal(3, probes.Distinct().Count());
        foreach (var key in probes)
        {
            var sample = new CalibrationProbe(key, 5);
            var (input, expected) = sample.Data(2);
            var region = sample.Program;
            Assert.Equal(key, ProbeKind.Of(region, region.Steps[0]));
            var tensor = Assert.Single(Cpu.Execute(region, input, default, default).Tensors);
            var result = MemoryMarshal.Cast<byte, float>(tensor);
            var reference = MemoryMarshal.Cast<byte, float>(expected);
            Assert.Equal(reference.Length, result.Length);
            for (int i = 0; i < result.Length; ++i)
                Assert.InRange(Math.Abs(reference[i] - result[i]), 0, 3e-6f);
        }
    }

    [Fact]
    public void ReverseTangentMatchesFiniteDifferencesWithANonzeroGate()
    {
        var full = new TensorSpec(ScalarType.Float32, [2, 4]);
        var half = new TensorSpec(ScalarType.Float32, [2, 2]);
        var derivative = new GatedLinearUnit(OperationKind.GluGradientTangent, -1);
        Region Build(long budget) => new([full, half, full, half, full], [new(derivative, [0, 1, 2, 3, 4])], [5], budget);
        var region = Build(4096);
        Assert.Throws<InvalidDataException>(() => Build(region.TensorBytes - 1));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(derivative, [half, full, full, half, full]));
        float[] x = [2, -2, 1, 2, 1, .5f, -2, -.5f];
        float[] dx = [1, 2, -.5f, 1, -.25f, .75f, .5f, 2];
        float[] g = [-2, 1, 1, 3];
        float[] dg = [.25f, -.5f, 2, -1];
        var grad = new Region([half, full], [new(new GatedLinearUnit(OperationKind.GluGradient, 1), [0, 1])], [2], 1024);
        byte[] At(float step)
        {
            var a = x.Zip(dx, (v, d) => v + d * step).ToArray();
            var b = g.Zip(dg, (v, d) => v + d * step).ToArray();
            return Assert.Single(Cpu.Execute(grad, [Raw(b), Raw(a)], default, default).Tensors);
        }
        var actual = MemoryMarshal.Cast<byte, float>(Assert.Single(Cpu.Execute(region,
            [At(0), Raw(g), Raw(x), Raw(dg), Raw(dx)], default, default).Tensors));
        const float h = 1f / 512;
        var left = MemoryMarshal.Cast<byte, float>(At(-h));
        var right = MemoryMarshal.Cast<byte, float>(At(h));
        for (int i = 0; i < actual.Length; ++i)
            Assert.InRange(Math.Abs(actual[i] - (right[i] - left[i]) / (2 * h)), 0, .0002f);
    }

    [Fact]
    public void NoiseShapeAndAmbiguousSignedOutputCannotBeIgnored()
    {
        var entry = AtenOperations.Resolve("rrelu_with_noise_backward", "")!;
        TensorSpec x = new(ScalarType.Float32, [3]);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new ActivationGradient(OperationKind.RReluGradient),
            [x, x, new(ScalarType.Float32, [1])]));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(entry, [x, x, x],
            new(new AtenNumber("lower", -1), new AtenNumber("upper", 0), new AtenFlag("training", false),
                new AtenFlag("self_is_result", true))));
    }
}
