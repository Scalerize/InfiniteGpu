using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class AttentionResultTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static TensorSpec F(params long[] dims) => new(ScalarType.Float32, dims);
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Fact]
    public void SyntheticPortsCoverEveryMaskKindAndBackwardResult()
    {
        var probes = ProbeKind.All().Where(p => p.AttentionProjection != null).ToArray();
        var profiles = probes.Select(p => p.AttentionProjection!).ToHashSet();
        Assert.Equal(probes.Length, profiles.Count);
        foreach (var layout in Enum.GetValues<AttentionResultLayoutKind>())
        foreach (var layer in new[] { new Attention(), new Attention(causal: true), new Attention(masked: true) })
        {
            for (int port = 0; port < 2; ++port)
                Assert.True(profiles.Remove(new(layer, port, false, layout)));
            // Only a supplied mask has a bias gradient in addition to dQ, dK and dV.
            for (int port = 0; port < (layer.Masked ? 4 : 3); ++port)
                Assert.True(profiles.Remove(new(layer, port, true, layout)));
        }
        Assert.Empty(profiles);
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void QueryKeyValueDerivativesMatchFiniteDifferences(bool masked, bool causal)
    {
        var layer = new Attention(causal, .625f, masked);
        var query = F(1, 1, 2, 2);
        var key = F(1, 1, 3, 2);
        var mask = F(2, 3);
        List<TensorSpec> shapes = [query, key, key];
        if (masked) shapes.Add(mask);
        float[][] inputs = [[.25f, .5f, -.5f, .75f], [.375f, .125f, -1, .25f, .5f, 1], [.25f, 1, .25f, -.25f, 1, -1]];
        float[] bias = [0, -.5f, .5f, float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity];
        float[] dy = [.5f, -.25f, .75f, .125f];
        System.Collections.Immutable.ImmutableArray<int> slots = [.. Enumerable.Range(0, shapes.Count)];
        var forward = new Region(shapes,
            [new(new AttentionResult(layer, 0), slots), new(new AttentionResult(layer, 1), slots)],
            [shapes.Count, shapes.Count + 1], 8192);
        Assert.True(forward.SharesAttentionResult(1));
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(forward, default)).Graph;
        Assert.Single(graph.Node.Where(n => n.OpType == "ReduceMax"));
        Assert.Single(graph.Node.Where(n => n.OpType == "Exp"));
        RegionResult Predict() => Cpu.Execute(forward,
            masked ? [.. inputs.Select(Bytes), Bytes(bias)] : [.. inputs.Select(Bytes)], default, default);
        var saved = Predict().Tensors;
        if (masked)
        {
            Assert.Equal(0f, BitConverter.ToSingle(saved[1], 4));
            Assert.Equal(0f, BitConverter.ToSingle(saved[0], 8));
        }
        List<TensorSpec> backwardInputs = [query, query, key, key, query, F(1, 1, 2)];
        if (masked) backwardInputs.Add(mask);
        int n = backwardInputs.Count;
        System.Collections.Immutable.ImmutableArray<int> ids = [.. Enumerable.Range(0, n)];
        var steps = Enumerable.Range(0, 3).Select(i => new RegionStep(new AttentionResult(layer, i, true), ids)).ToArray();
        Region Build(long budget) => new(backwardInputs, steps, [n, n + 1, n + 2], budget);
        var backward = Build(8192);
        Assert.True(backward.SharesAttentionResult(1));
        Assert.True(backward.SharesAttentionResult(2));
        Assert.Throws<InvalidDataException>(() => Build(backward.TensorBytes - 1));
        Assert.Equal(new AttentionResultLayout((AttentionResult)steps[0].Operation, [.. backwardInputs]).Work,
            RegionWork.Estimate(backward));
        List<byte[]> data = [Bytes(dy), .. inputs.Select(Bytes), .. saved];
        if (masked) data.Add(Bytes(bias));
        var derivatives = Cpu.Execute(backward, data, default, default).Tensors;
        double Loss()
        {
            var y = MemoryMarshal.Cast<byte, float>(Predict().Tensors[0]);
            double loss = 0;
            for (int j = 0; j < y.Length; ++j) loss += y[j] * dy[j];
            return loss;
        }
        for (int port = 0; port < inputs.Length; ++port)
        {
            var gradient = MemoryMarshal.Cast<byte, float>(derivatives[port]);
            const float h = 1f / 512;
            for (int i = 0; i < gradient.Length; ++i)
            {
                inputs[port][i] += h;
                double up = Loss();
                inputs[port][i] -= 2 * h;
                double down = Loss();
                inputs[port][i] += h;
                Assert.InRange(Math.Abs(gradient[i] - (up - down) / (2 * h)), 0, .0002);
            }
        }
    }

    [Fact]
    public void InvalidSavedShapesHeadBroadcastAndDropoutAreRejected()
    {
        var query = F(1, 2, 3, 4);
        var key = F(1, 2, 5, 4);
        var layer = new Attention();
        var result = new AttentionResult(layer, 0);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(result,
            [query, F(1, 1, 5, 4), F(1, 1, 5, 4)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(result, [query, key, F(1, 2, 5, 3)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new AttentionResult(layer, 0, true),
            [query, query, key, key, query, F(1, 3, 2)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new AttentionResult(new Attention(masked: true), 1),
            [query, key, key, new(ScalarType.Bool, [3, 5])]));
        var signature = AtenOperations.Resolve("_scaled_dot_product_flash_attention_for_cpu", "")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(signature,
            [query, key, key], new(new AtenNumber("dropout_p", .5))));
    }
}
