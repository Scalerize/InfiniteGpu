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

public sealed class DetectionTests
{
    internal static void Source(ModelProto model, TopDetection op)
    {
        var graph = model.Graph;
        graph.Node.Clear();
        graph.Initializer.Clear();
        graph.Initializer.Add(new TensorProto { Name = "limit", DataType = 7, Int64Data = { 1 } });
        var node = new NodeProto
        {
            OpType = "NonMaxSuppression", Input = { graph.Input[0].Name, graph.Input[1].Name, "limit" },
            Output = { graph.Output[0].Name },
            Attribute = { new AttributeProto { Name = "center_point_box", Type = Attr.Int, I = op.CenterBoxes ? 1 : 0 } }
        };
        if (op.OverlapThreshold is float overlap)
        {
            node.Input.Add("overlap");
            graph.Initializer.Add(new TensorProto { Name = "overlap", DataType = 1, FloatData = { overlap } });
        }
        if (op.ScoreThreshold is float score)
        {
            if (op.OverlapThreshold == null) node.Input.Add("");
            node.Input.Add("score");
            graph.Initializer.Add(new TensorProto { Name = "score", DataType = 1, FloatData = { score } });
        }
        graph.Node.Add(node);
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(11, true)]
    public void TheFirstWinnerIsIndependentOfOverlapAndBoxEncoding(int revision, bool center)
    {
        var probe = new CalibrationProbe(ProbeKind.All().Single(k => k.Operation == OperationKind.NonMaxSuppression), 4);
        var region = probe.Program;
        var (data, expected) = probe.Data(2);
        var model = RegionModel.Build(region, default);
        model.OpsetImport[0].Version = revision;
        Source(model, new TopDetection(center, scoreThreshold: .25f));
        var node = Assert.Single(model.Graph.Node);
        var op = Assert.IsType<TopDetection>(OnnxOperations.Normalize(node, revision, 3,
            sourceParameters: [null, null, model.Graph.Initializer[0], null, model.Graph.Initializer[1]]));
        var rebound = new Region([region.Values[0], region.Values[1]], [new(op, [0, 1])], [2], region.TensorBytes);
        Assert.True(rebound.RequiresInputValidation);
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        Assert.Equal(expected, OnnxRevisionTests.RunOriginal(model, rebound, data, options));
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        Assert.Equal(expected, Assert.Single(runtime.Execute(rebound, data, default, default).Tensors));
        // Reuse the same program for a different frame. No stale score decision may be cached.
        foreach (float invalid in new[] { -.5f, .25f, float.NaN, float.PositiveInfinity, float.Epsilon })
        {
            var scores = MemoryMarshal.Cast<byte, float>(data[1]);
            scores[..5].Fill(-1f);
            scores[2] = invalid;
            Assert.Throws<NotSupportedException>(() => rebound.ValidateIndexedInputs(data, default));
        }
        MemoryMarshal.Cast<byte, float>(data[1])[..5].Fill(.9f);
        Assert.Throws<NotSupportedException>(() => rebound.ValidateIndexedInputs(data, default));
        Assert.Throws<OperationCanceledException>(() => rebound.ValidateIndexedInputs(data, new CancellationToken(true)));
        Assert.Throws<InvalidDataException>(() => rebound.ValidateIndexedInputs([data[0], new byte[1]], default));
        var fresh = probe.Data(3);
        Assert.Equal(fresh.Expected, Assert.Single(runtime.Execute(rebound, fresh.Inputs, default, default).Tensors));
    }

    [Fact]
    public void VariableOutputAndUntrustedIntermediateScoresStayOutOfFixedRegions()
    {
        var node = new NodeProto { OpType = "NonMaxSuppression", Input = { "boxes", "scores", "limit" }, Output = { "out" } };
        Assert.IsType<DataSelection>(OnnxOperations.Normalize(node, 11, 3));
        foreach (long limit in new[] { -1L, 0, 2, long.MaxValue })
            Assert.Null(OnnxOperations.Normalize(node, 11, 3,
                sourceParameters: [null, null, new TensorProto { Name = "limit", DataType = 7, Int64Data = { limit } }]));
        var boxes = new TensorSpec(ScalarType.Float32, [2, 4, 4]);
        var scores = new TensorSpec(ScalarType.Float32, [2, 3, 4]);
        Assert.Throws<NotSupportedException>(() => new Region([boxes, scores],
            [new(new TensorOperation(OperationKind.Sin), [1]), new(new TopDetection(), [0, 2])], [3], 1 << 20));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new TopDetection(),
            [boxes, new(ScalarType.Float32, [2, 3, 3])]));
    }
}
