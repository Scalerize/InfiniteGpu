using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Attr = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SpectralSignatureTests
{
    private static AttributeProto Int(string name, long value) => new() { Name = name, Type = Attr.Int, I = value };
    private static TensorProto Scalar(string name, long value) => new() { Name = name, DataType = 7, Int64Data = { value } };

    // Rebuild the single submitted ONNX operator independently of the executable lowering.
    internal static void Source(ModelProto model, SpectralTransform op, int opset)
    {
        var graph = model.Graph;
        graph.Node.Clear();
        graph.Initializer.Clear();
        var node = new NodeProto
        {
            OpType = op.Kind.ToString(), Input = { graph.Input[0].Name }, Output = { graph.Output[0].Name },
            Attribute = { Int("onesided", op.OneSided ? 1 : 0) }
        };
        if (op.Kind == OperationKind.STFT)
        {
            graph.Initializer.Add(Scalar("hop", op.Step));
            node.Input.Add("hop");
            if (op.Window) node.Input.Add(graph.Input[1].Name);
            else if (op.Length != null) node.Input.Add("");
            if (op.Length is int width)
            {
                graph.Initializer.Add(Scalar("width", width));
                node.Input.Add("width");
            }
        }
        else
        {
            node.Attribute.Add(Int("inverse", op.Inverse ? 1 : 0));
            if (op.Length is int n)
            {
                node.Input.Add("n");
                graph.Initializer.Add(Scalar("n", n));
            }
            if (opset < 20) node.Attribute.Add(Int("axis", op.Axis));
            else
            {
                if (op.Length == null) node.Input.Add("");
                node.Input.Add("axis");
                graph.Initializer.Add(Scalar("axis", op.Axis - graph.Input[0].Type.TensorType.Shape.Dim.Count));
            }
        }
        graph.Node.Add(node);
    }

    [Fact]
    public void EveryCalibrationModeMatchesATrigonometricProjection()
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var keys = ProbeKind.All().Where(p => p.Operation is OperationKind.DFT or OperationKind.STFT).ToArray();
        Assert.Equal(12, keys.Distinct().Count());
        foreach (var key in keys)
        {
            var probe = new CalibrationProbe(key, 3);
            var program = probe.Program;
            var (data, expected) = probe.Data(7);
            Assert.Equal(key, ProbeKind.Of(program, Assert.Single(program.Steps)));
            var result = runtime.Execute(program, data, default, default);
            Assert.Equal(Processor.Cpu, result.ObservedTarget.Processor);
            SpatialNormTests.Compare(key.Operation.ToString(), expected, Assert.Single(result.Tensors));
            // Exercise the FP32 graph even on hosts without DirectML. This does not claim GPU placement.
            var model = RegionModel.Build(program, default, directMl: true);
            SpatialNormTests.Compare("FP32 export", expected, OnnxRevisionTests.RunOriginal(model, program, data, options));
        }
    }

    [Theory]
    [InlineData(17, 3)]
    [InlineData(20, 7)]
    public void NoncontiguousAxisResizesBeforeTransform(int opset, int n)
    {
        var signal = new TensorSpec(ScalarType.Float32, [2, 5, 3, 1]);
        var op = SpectralTransform.Discrete(1, n);
        var region = new Region([signal], [new(op, [0])], [1], 1 << 20);
        var model = RegionModel.Build(region, default);
        Source(model, op, opset);
        var node = Assert.Single(model.Graph.Node);
        Assert.Equal(op, OnnxOperations.Normalize(node, opset, 4,
            sourceParameters: [null, ..model.Graph.Initializer]));
        float[] samples = [.. Enumerable.Range(0, 30).Select(i => (i % 7 - 3) * .125f)];
        byte[][] data = [MemoryMarshal.AsBytes(samples.AsSpan()).ToArray()];
        var expected = new byte[region.Values[1].Bytes];
        var values = MemoryMarshal.Cast<byte, float>(expected);
        for (int b = 0; b < 2; ++b)
        for (int c = 0; c < 3; ++c)
        for (int k = 0; k < n; ++k)
        {
            double re = 0, im = 0;
            for (int t = 0; t < Math.Min(n, 5); ++t)
            {
                var (sin, cos) = Math.SinCos(-Math.Tau * k * t / n);
                float x = samples[b * 15 + t * 3 + c];
                re += x * cos;
                im += x * sin;
            }
            int offset = ((b * n + k) * 3 + c) * 2;
            values[offset] = (float)re;
            values[offset + 1] = (float)im;
        }
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region, data, default, default);
        SpatialNormTests.Compare("packed DFT", expected, Assert.Single(result.Tensors));
    }

    [Fact]
    public void StaticScalarsRespectRevisionAndRejectDynamicOrMalformedBindings()
    {
        var node = new NodeProto { OpType = "DFT", Input = { "x" }, Output = { "y" } };
        Assert.Equal(SpectralTransform.Discrete(1), OnnxOperations.Normalize(node, 17, 4));
        Assert.Equal(SpectralTransform.Discrete(2), OnnxOperations.Normalize(node, 20, 4));
        node.Attribute.Add(Int("axis", 1));
        Assert.Null(OnnxOperations.Normalize(node, 20, 4));
        node.Attribute.Clear();
        node.Input.Add("");
        node.Input.Add("a");
        Assert.Null(OnnxOperations.Normalize(node, 20, 4));
        Assert.Null(OnnxOperations.Normalize(node, 17, 4, sourceParameters: [null, null, Scalar("a", 0)]));
        foreach (long axis in new[] { -5L, -1, 3, long.MaxValue })
            Assert.Null(OnnxOperations.Normalize(node, 20, 4, sourceParameters: [null, null, Scalar("a", axis)]));
        Assert.Null(OnnxOperations.Normalize(node, 20, 4, sourceParameters: [null, null, Scalar("other", 0)]));
        node.OpType = "STFT";
        node.Input[1] = "hop";
        node.Input[2] = "w";
        node.Input.Add("n");
        Assert.Null(OnnxOperations.Normalize(node, 17, 3));
        Assert.Null(OnnxOperations.Normalize(node, 17, 3,
            sourceParameters: [null, Scalar("hop", 0), null, Scalar("n", 4)]));
        Assert.Null(OnnxOperations.Normalize(node, 17, 3,
            sourceParameters: [null, Scalar("hop", 2), null, Scalar("n", -1)]));
        Assert.Equal(SpectralTransform.Framed(2, 4, true), OnnxOperations.Normalize(node, 17, 3,
            sourceParameters: [null, Scalar("hop", 2), null, Scalar("n", 4)]));
    }

    [Fact]
    public void FrameGeometryAndTemporaryBuffersAreBounded()
    {
        var x = new TensorSpec(ScalarType.Float32, [2, 17, 1]);
        var window = new TensorSpec(ScalarType.Float32, [5]);
        var stft = SpectralTransform.Framed(3, window: true);
        Region Build(long budget) => new([x, window], [new(stft, [0, 1])], [2], budget);
        var region = Build(1 << 20);
        Assert.Equal([2L, 5, 3, 2], region.Values[2].Dimensions.ToArray());
        Assert.True(RegionWork.Estimate(region) > 2 * 5 * 5);
        Assert.Throws<InvalidDataException>(() => Build(region.TensorBytes - 1));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(SpectralTransform.Framed(3, 4, true), [x, window]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(SpectralTransform.Framed(3, 18), [x]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(SpectralTransform.Framed(3),
            [new(ScalarType.Float32, [2, 17, 2])]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(SpectralTransform.Discrete(2), [x]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(SpectralTransform.Discrete(1, int.MaxValue), [x]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(
            SpectralTransform.Discrete(1, inverse: true, oneSided: true), [x]));
    }
}
