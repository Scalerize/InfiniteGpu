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

public sealed class CtcAlignmentTests
{
    private static byte[] F(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] I(params long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static TensorSpec Floats(params long[] dims) => new(ScalarType.Float32, dims);
    private static TensorSpec Longs(params long[] dims) => new(ScalarType.Int64, dims);

    [Fact]
    public void RepeatedLabelsRequireASeparatingBlankAndGradientsMatchEnumeratedPaths()
    {
        const int time = 4;
        const int vocab = 3;
        float[] p = [.5f,.25f,.25f, .25f,.5f,.25f, .25f,.25f,.5f, .125f,.75f,.125f];
        TensorSpec[] shapes = [Floats(time,1,vocab), Longs(1,2), Floats(1)];
        CtcAlignment Port(CtcPort port) => new(port, 0, LossReduction.None, false, [time], [2]);
        var region = new Region(shapes, [
            new(Port(CtcPort.NegativeLogLikelihood), [0,1]),
            new(Port(CtcPort.LogAlpha), [0,1]),
            new(Port(CtcPort.Gradient), [2,0,1,3,4])
        ], [3,5], 8192);
        byte[][] data = [F([.. p.Select(value => MathF.Log(value))]), I(1,1), F(2)];
        var wire = RegionModel.CompileCpu(region, default);
        var graph = ModelProto.Parser.ParseFrom(wire);
        var restored = RegionModel.ReadCpu(graph, wire, 8192, default);
        RegionPackage.Validate(restored, data, default);
        var actual = RegionRuntime.ManagedOnly.Execute(restored, data, default, default).Tensors;
        // Enumerate all C^T raw paths. Collapse runs before erasing blanks.
        double total = 0;
        var mass = new double[p.Length];
        for (int path = 0; path < 81; ++path)
        {
            int value = path;
            double probability = 1;
            var raw = new int[time];
            var symbols = new List<int>();
            for (int t = 0; t < raw.Length; ++t)
            {
                int symbol = value % vocab;
                value /= vocab;
                raw[t] = symbol;
                probability *= p[t * vocab + symbol];
                if (symbol != 0 && (t == 0 || raw[t - 1] != symbol)) symbols.Add(symbol);
            }
            if (symbols is not [1,1]) continue;
            total += probability;
            for (int t = 0; t < raw.Length; ++t) mass[t * vocab + raw[t]] += probability;
        }
        Assert.InRange(Math.Abs(BitConverter.ToSingle(actual[0]) + Math.Log(total)), 0, 3e-6);
        var gradient = MemoryMarshal.Cast<byte, float>(actual[1]);
        for (int i = 0; i < gradient.Length; ++i)
            Assert.InRange(Math.Abs(gradient[i] - 2 * (p[i] - mass[i] / total)), 0, 3e-6);

        graph.Graph.Node[0].Attribute.Single().Ints[3] = 8;
        Assert.Throws<InvalidDataException>(() => RegionModel.ReadCpu(graph, graph.ToByteArray(), 8192, default));
        Assert.Throws<InvalidDataException>(() => new Region(shapes, region.Steps, [3,5], region.TensorBytes - 1));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(17)]
    [InlineData(263)]
    public void MixedScalarVectorAndTileTailsAgreeWithClosedForm(int vocab)
    {
        foreach (var key in ProbeKind.All().Where(p => p.Alignment != null))
        {
            var sample = new CalibrationProbe(key, vocab);
            var (input, expected) = sample.Data(2);
            var region = sample.Program;
            Assert.Equal(key, ProbeKind.Of(region, region.Steps[0]));
            var tensor = Assert.Single(RegionRuntime.ManagedOnly.Execute(region, input, default, default).Tensors);
            if (key.Alignment == CtcPort.LogAlpha)
            {
                Assert.Equal(expected, tensor);
                var cells = MemoryMarshal.Cast<byte, float>(tensor).ToArray();
                Assert.Equal(new[] { 2, 3, 4, 9 }, Enumerable.Range(0, cells.Length)
                    .Where(i => float.IsNegativeInfinity(cells[i])).ToArray());
            }
            var result = MemoryMarshal.Cast<byte, float>(tensor);
            var reference = MemoryMarshal.Cast<byte, float>(expected);
            Assert.Equal(reference.Length, result.Length);
            for (int i = 0; i < result.Length; ++i)
                Assert.True(reference[i] == result[i] || Math.Abs(reference[i] - result[i]) <= 2e-6f);
        }
    }

    [Fact]
    public void LengthsAreBoundedAndUnusedPaddedLabelsAreNotRead()
    {
        var loss = new CtcAlignment(CtcPort.Loss, 0, LossReduction.Mean, true);
        TensorSpec[] specs = [Floats(2,2,3), Longs(2,2), Longs(2), Longs(2)];
        var layout = new CtcLayout(loss, specs);
        var result = new byte[4];
        void Run(long length, long label, CancellationToken token = default) =>
            ManagedArithmetic.Run(loss, specs,
                [F([.. Enumerable.Repeat(-1f, 12)]), I(label,1,999,999), I(length,1), I(2,0)],
                layout.Output, result, token);
        Run(2, 1);
        // Impossible repeated target becomes zero. The empty target has one blank frame.
        Assert.Equal(.5f, BitConverter.ToSingle(result));
        Assert.Throws<InvalidDataException>(() => Run(2, 0));
        Assert.Throws<InvalidDataException>(() => Run(2, 3));
        Assert.Throws<InvalidDataException>(() => Run(2, -1));
        Assert.Throws<InvalidDataException>(() => Run(3, 1));
        Assert.Throws<OperationCanceledException>(() => Run(2, 1, new(true)));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(
            new CtcAlignment(CtcPort.LogAlpha, 0, LossReduction.None, false, [2,1], [2,2]), specs[..2]));
    }
}
