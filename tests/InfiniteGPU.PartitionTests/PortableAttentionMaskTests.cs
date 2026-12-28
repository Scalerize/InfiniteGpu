using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Formats.Onnx;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class PortableAttentionMaskTests
{
    private const int Budget = 1 << 20;

    [Theory]
    [InlineData(23, 1)]
    [InlineData(23, 9)]
    [InlineData(24, 1)]
    [InlineData(24, 9)]
    public void MaskWithoutLengthsUsesTheDeclaredOpsetOnEveryInvocation(int opset, int type)
    {
        var model = DynamicModel(opset, type);
        byte[] source = model.ToByteArray();
        var admission = new ExecutionAdmission(source, Budget, Budget, default);
        var lowered = ModelProto.Parser.ParseFrom(admission.Executable);
        Assert.Same(lowered, PortableKernels.Lower(lowered, default));
        Assert.Equal(opset == 24, lowered.Graph.Node.Any(n => n.OpType == "Pad"));
        Assert.Equal(source, model.ToByteArray());

        // ONNX defs/nn/old.cc Attention-23 broadcasts. Attention-24 pads on the
        // right before adding the bias (reference/ops/op_attention.py).
        // With Q=K=0 each visible V contributes equally. For a one-column mask
        // over [2,10] this gives 6 in opset 23 and 2 in opset 24.
        foreach (var (rows, keys, width) in new[] { (1, 2, 1), (3, 3, opset == 24 ? 2 : 1), (2, 3, 3) })
        {
            NamedOnnxValue[] data = Inputs(type, rows, keys, width);
            long peak = admission.Verify(data, default);
            Assert.Throws<InsufficientMemoryException>(() =>
                new ExecutionAdmission(source, peak - 1, Budget, default).Verify(data, default));
            var result = Inference.Run(admission.Executable, data);
            admission.VerifyOutputs(result.Values.Select(t => InferenceTensors.Copy(t, Budget)).ToArray());
            var y = result["y"].AsTensor<float>();
            var scores = result["scores"].AsTensor<float>();
            int visible = opset == 24 ? width : keys;
            for (int b = 0; b < rows; b++)
            {
                for (int j = 0; j < keys; j++)
                    Assert.Equal(j < visible ? 1f / visible : 0f, scores[b, 0, 0, j], 6);
                float expected = 100 * b + 2 + 4 * (visible - 1);
                for (int d = 0; d < 4; d++) Assert.InRange(Math.Abs(y[b, 0, 0, d] - expected), 0f, 6e-5f);
            }

            if (rows != 3) continue;
            var stages = Compiler.Compile(source, data, Budget, 2, microBatchCount: 2);
            Assert.Equal(2, stages.Count);
            for (int i = 0; i < 2; i++)
                Inference.Compare(admission.Executable, stages, InferenceTensors.Slice(data, i, 2).ToArray());
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    public void ConstantMaskPrefixCoversPastKeysFirst(int type)
    {
        var model = Model();
        model.OpsetImport[0].Version = 24;
        var graph = model.Graph;
        var inputs = new List<NamedOnnxValue>();
        foreach (string name in new[] { "q", "k", "v", "pk", "pv" })
        {
            graph.Input.Add(Tensor(name, 1, 1, 1, 1, 4));
            float value = name == "pv" ? 2f : name == "v" ? 10f : 0f;
            inputs.Add(Input(name, Enumerable.Repeat(value, 4).ToArray(), 1, 1, 1, 4));
        }
        var mask = new TensorProto { Name = "mask", DataType = type, Dims = { 1, 1, 1, 1 } };
        if (type == 9) mask.Int32Data.Add(1);
        else mask.FloatData.Add(0f);
        graph.Initializer.Add(mask);
        graph.Node.Add(Op("Attention", ["q", "k", "v", "mask", "pk", "pv"], "y", "present_k", "present_v"));
        graph.Output.Add(Tensor("y", 1, 1, 1, 1, 4));
        graph.Output.Add(Tensor("present_k", 1, 1, 1, 2, 4));
        graph.Output.Add(Tensor("present_v", 1, 1, 1, 2, 4));

        var admission = new ExecutionAdmission(model.ToByteArray(), Budget, Budget, default);
        admission.Verify(inputs, default);
        var result = Inference.Run(admission.Executable, inputs);
        admission.VerifyOutputs(result.Values.Select(t => InferenceTensors.Copy(t, Budget)).ToArray());
        Assert.All(result["y"].AsTensor<float>(), value => Assert.Equal(2f, value, 6));
        var present = result["present_v"].AsTensor<float>();
        Assert.Equal(2f, present[0, 0, 0, 0]);
        Assert.Equal(10f, present[0, 0, 1, 0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AReusablePhysicalMaskCannotSilentlyBroadcastAShortFeed(bool shared)
    {
        var model = DynamicModel(24, 1);
        var axes = model.Graph.Input[3].Type.TensorType.Shape.Dim;
        if (shared) axes.RemoveAt(0);
        foreach (var dim in axes) dim.ClearValue();
        Assert.Same(model, PortableKernels.Lower(model, default));
        var admission = new ExecutionAdmission(model.ToByteArray(), Budget, Budget, default);
        admission.Verify(Feed(2), default);
        var error = Assert.Throws<NotSupportedException>(() => admission.Verify(Feed(1), default));
        Assert.Contains("mask width", error.Message);

        NamedOnnxValue[] Feed(int width)
        {
            var data = Inputs(1, 1, 2, width);
            if (shared) data[3] = Input("mask", new float[width], 1, 1, width);
            return data;
        }
    }

    [Fact]
    public void ASharedKeySymbolNeedsNoExtraPaddingOrCopy()
    {
        var model = DynamicModel(24, 1);
        model.Graph.Input[3].Type.TensorType.Shape.Dim[^1].DimParam = "keys";
        Assert.Same(model, PortableKernels.Lower(model, default));
    }

    private static ModelProto DynamicModel(int opset, int type)
    {
        var model = Model();
        model.OpsetImport[0].Version = opset;
        var graph = model.Graph;
        graph.Input.Add(Tensor("q", 1, "batch", 1, 1, 4));
        graph.Input.Add(Tensor("k", 1, "batch", 1, "keys", 4));
        graph.Input.Add(Tensor("v", 1, "batch", 1, "keys", 4));
        graph.Input.Add(Tensor("mask", type, "batch", 1, 1, "width"));
        var op = Op("Attention", ["q", "k", "v", "mask"], "y", "", "", "scores");
        op.Attribute.Add(OnnxExpression.Integer("qk_matmul_output_mode", 3));
        graph.Node.Add(op);
        graph.Output.Add(Tensor("y", 1, "batch", 1, 1, 4));
        graph.Output.Add(Tensor("scores", 1, "batch", 1, 1, "keys"));
        return model;
    }

    private static NamedOnnxValue[] Inputs(int type, int rows, int keys, int width) =>
    [
        Input("q", new float[rows * 4], rows, 1, 1, 4),
        Input("k", new float[rows * keys * 4], rows, 1, keys, 4),
        Input("v", Enumerable.Range(0, rows * keys * 4)
            .Select(i => (float)(100 * (i / 4 / keys) + 2 + 8 * (i / 4 % keys))).ToArray(), rows, 1, keys, 4),
        type == 9 ? Input("mask", Enumerable.Repeat(true, rows * width).ToArray(), rows, 1, 1, width) :
            Input("mask", new float[rows * width], rows, 1, 1, width)
    ];
}
