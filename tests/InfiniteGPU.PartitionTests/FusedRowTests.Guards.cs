using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class FusedRowTests
{
    [Theory]
    [InlineData("FusedGemm", "transA")]
    [InlineData("FusedMatMul", "transBatchA")]
    public void CoincidentalDimensionsDoNotProveAFreeAxis(string op, string attribute)
    {
        var g = new Sample(op);
        bool matrix = attribute == "transA";
        int[] tail = matrix ? [5] : [5, 5];
        var z = g.Run(op, [g.Vectors("x", tail), g.Numbers("w", [5, 5])], "z", true, Int(attribute, 1));
        Reject(g.Finish(z, tail));
    }

    [Theory]
    [InlineData("bias")]
    [InlineData("shared-skip")]
    [InlineData("scale-axis")]
    [InlineData("zero-axis")]
    [InlineData("shared-mask")]
    [InlineData("shared-positions")]
    [InlineData("channels")]
    [InlineData("scale-input")]
    [InlineData("softmax")]
    [InlineData("quantized-activation")]
    [InlineData("rms-axis")]
    public void RebindingDoesNotConfuseRowsChannelsAndStatistics(string role)
    {
        var data = role switch
        {
            "bias" => Biased(),
            "shared-skip" => Floating("SkipLayerNormalization"),
            "shared-mask" => Floating("EmbedLayerNormalization"),
            "shared-positions" => Floating("Positions"),
            "channels" => Quantized("ConvChannels"),
            "softmax" => Quantized("QLinearSoftmax"),
            "quantized-activation" => Packed(false),
            "rms-axis" => Floating("RMSNormalization"),
            _ => Quantized("PerChannel")
        };
        var g = data.Model.Graph;
        ValueInfoProto Port(string name) => g.Input.Single(t => t.Name == name);
        switch (role)
        {
            case "bias": Port("b").Type.TensorType.Shape.Dim[0].DimParam = "batch"; break;
            case "shared-skip": Port("skip").Type.TensorType.Shape.Dim[0].DimValue = Rows; break;
            case "shared-mask": Port("mask").Type.TensorType.Shape.Dim[0].DimValue = Rows; break;
            case "shared-positions": Port("indices").Type.TensorType.Shape.Dim[0].DimValue = Rows; break;
            case "channels": Port("channels").Type.TensorType.Shape.Dim[0].DimParam = "batch"; break;
            case "scale-axis" or "zero-axis": g.Node[role == "zero-axis" ? 1 : 0].Attribute[0].I = 0; break;
            case "scale-input": Port("scale").Type.TensorType.Shape.Dim[0].DimParam = "batch"; break;
            case "softmax": g.Node.Single(n => n.OpType == "QLinearSoftmax").Attribute[0].I = 0; break;
            case "quantized-activation": g.Node[0].Attribute.Single(a => a.Name == "accuracy_level").I = 4; break;
            case "rms-axis": g.Node[0].Attribute.Add(Int("axis", 0)); break;
        }
        Reject(data);

        static SharedInputFixture Biased()
        {
            var g = new Sample("bias");
            var output = g.Run("BiasGelu", [g.Vectors("x", 3, 5), g.Numbers("b", [5])], "z", true);
            return g.Finish(output, 3, 5);
        }
    }

    [Theory]
    [InlineData("domain")]
    [InlineData("version")]
    [InlineData("effects")]
    [InlineData("shape")]
    public void ANameAloneCannotInheritASplittingRule(string change)
    {
        var data = Floating("Gelu");
        var model = data.Model;
        var key = new OperatorKey(MicrosoftDomain, "Gelu", 1);
        OperatorShapes? shapes = null;
        IOperatorSchemas? schemas = null;
        switch (change)
        {
            case "domain":
                model.OpsetImport[1].Domain = model.Graph.Node[0].Domain = "custom";
                model.Graph.ValueInfo.Add(Tensor("z", 1, "batch", 3, 16));
                break;
            case "version": model.OpsetImport[1].Version = 2; break;
            case "effects": schemas = new OperatorSchemas([new(key, PartitionRule.Pointwise, OperatorEffects.State)]); break;
            case "shape": shapes = new OperatorShapes([(key, Copy)], OperatorShapes.Standard); break;
        }
        var feeds = TensorLayout.ReadInputs(data.Inputs);
        Assert.Throws<NotSupportedException>(() =>
        {
            var graph = new OnnxGraph(model, feeds, new OnnxWeights(null), default, schemas: schemas, shapes: shapes);
            MicroBatches.Inspect(graph, feeds, true);
        });

        static TensorLayout Copy(in ShapeCall call, int index, TensorLayout? declared) => call.Input(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DynamicRangesAcrossSamplesChangeTheFirstPrediction(bool fused)
    {
        var g = new Sample("batch_extrema");
        var x = g.Feed("x", new float[] { .12f, .22f, .17f, .31f, .43f, .55f, .63f, .78f, -900, 1000 },
            [5, 2], true);
        string z;
        if (fused)
            z = g.Run("DynamicQuantizeMatMul", [x, g.Feed("w", new byte[] { 1, 2, 1, 1 }, [2, 2]),
                g.Feed("factor", new[] { 1f }, [])], "z", true);
        else
        {
            g.Run("DynamicQuantizeLinear", [x], "q");
            z = g.Run("DequantizeLinear", ["q", "scale", "zero"], "z");
        }
        var data = g.Finish(z, 2);
        if (!fused) data.Model.Graph.Node[0].Output.Add(["scale", "zero"]);
        var source = data.Model.ToByteArray();
        var reference = Inference.Run(source, data.Inputs)["y"].AsTensor<float>();
        var subset = InferenceTensors.Slice(data.Inputs, 0, 3, ["x"]).ToArray();
        var local = Inference.Run(source, subset)["y"].AsTensor<float>();
        Assert.True(Math.Abs(reference.GetValue(0) - local.GetValue(0)) > .05f);
        Reject(data);
    }

    private static void Reject(SharedInputFixture data)
    {
        Assert.Equal(1, Assert.Single(Compile(data, 1, 1)).MicroBatchCount);
        Assert.Throws<NotSupportedException>(() => Compile(data, 3));
    }
}
