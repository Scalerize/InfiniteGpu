using System.Security.Cryptography;
using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

/// <summary>Adjoints emitted by portable gather, activation, normalization and convolution lowering.</summary>
public sealed class SgdAdjointTests
{
    private static AttributeProto Int(string name, long value) =>
        new() { Name = name, Type = AttributeProto.Types.AttributeType.Int, I = value };

    private static NodeProto Swap(string input, string output)
    {
        var node = Op("Transpose", [input], output);
        node.Attribute.Add(new AttributeProto { Name = "perm", Type = AttributeProto.Types.AttributeType.Ints,
            Ints = { 1, 0, 2 } });
        return node;
    }

    private static void Mean(ModelProto model, string name, bool invalid = false)
    {
        var g = model.Graph;
        var loss = Op("ReduceMean", [name], "loss");
        loss.Attribute.Add(Int("keepdims", 0));
        g.Node.Add(loss);
        g.Output.Add(Tensor("loss", 1));
        g.Node.Add(Op("Shape", [name], "layout"));
        g.Node.Add(Op("Size", [name], "n"));
        g.Node.Add(Op("CastLike", ["n", name], "elements"));
        g.Initializer.Add(new TensorProto { Name = "one", DataType = 1, FloatData = { 1f } });
        g.Node.Add(Op(invalid ? "Mul" : "Div", ["one", "elements"], "scale"));
        g.Node.Add(Op("Expand", ["scale", "layout"], "dy"));
    }

    private static ModelProto Filter(string? invalid)
    {
        var model = Model();
        var g = model.Graph;
        g.Input.Add(Tensor("x", 1, "batch", 3, 5));
        g.Initializer.Add(new TensorProto { Name = "w", DataType = 1, Dims = { 4, 3, 3 },
            FloatData = { Enumerable.Range(1, 36).Select(i => (i - 17f) / 64f) } });
        g.Node.Add(Op("Conv", ["x", "w"], "projection"));
        Mean(model, "projection", invalid == "count");
        g.Node.Add(Swap("x", "samples"));
        g.Node.Add(Swap("dy", "upstream"));
        g.Node.Add(Op("Conv", ["samples", "upstream"], "dw"));
        g.Node.Add(Swap("dw", "gradient"));
        g.Output.Add(Tensor("gradient", 1, 4, 3, 3));
        return model;
    }

    private static ModelProto Pooled(string? invalid)
    {
        var model = Model();
        model.OpsetImport[0].Version = 18;
        var g = model.Graph;
        g.Input.Add(Tensor("x", 1, "batch", 3, 5));
        g.Initializer.Add(new TensorProto { Name = "token", DataType = 7, Int64Data = { 1 } });
        g.Initializer.Add(new TensorProto { Name = "zero", DataType = 1, FloatData = { 0f } });
        g.Initializer.Add(new TensorProto { Name = "axis1", DataType = 7, Dims = { 1 }, Int64Data = { 1 } });
        g.Initializer.Add(new TensorProto { Name = "axis0", DataType = 7, Dims = { 1 }, Int64Data = { 0 } });
        var gather = Op("Gather", ["x", "token"], "pooled");
        gather.Attribute.Add(Int("axis", 1));
        g.Node.Add(gather);
        g.Node.Add(Op("Relu", ["pooled"], "scores"));
        Mean(model, "scores");
        g.Node.Add(Op("Greater", ["scores", "zero"], "positive"));
        g.Node.Add(Op("Where", ["positive", "dy", invalid == "offset" ? "one" : "zero"], "updates"));
        g.Node.Add(Op("Shape", ["x"], "inputShape"));
        g.Node.Add(Op("Expand", [invalid == "origin" ? "one" : "zero", "inputShape"], "zeros"));
        g.Node.Add(Swap("zeros", "scatterBase"));
        var scatter = Op("ScatterND", ["scatterBase", "axis1", "updates"], "tokens");
        scatter.Attribute.Add(new AttributeProto { Name = "reduction", Type = AttributeProto.Types.AttributeType.String,
            S = ByteString.CopyFromUtf8(invalid == "nonlinear" ? "max" : "add") });
        g.Node.Add(scatter);
        g.ValueInfo.Add(Tensor("tokens", 1, 3, "batch", 5));
        g.Node.Add(Swap("tokens", "rows"));
        foreach (var node in new[] { Op("ReduceMean", ["rows", "axis1"], "features"),
                     Op("ReduceSum", ["features", "axis0"], "gradient") })
        {
            node.Attribute.Add(Int("keepdims", 0));
            g.Node.Add(node);
        }
        g.Output.Add(Tensor("gradient", 1, 5));
        return model;
    }

    private static ModelProto Packed(string? invalid)
    {
        var model = Model();
        var g = model.Graph;
        g.Input.Add(Tensor("x", 1, "batch", 3, 5));
        g.Initializer.Add(new TensorProto { Name = "w", DataType = 1, Dims = { 5, 4 },
            FloatData = { Enumerable.Range(1, 20).Select(i => (i - 10f) / 32f) } });
        g.Node.Add(Op("MatMul", ["x", "w"], "projection"));
        Mean(model, "projection");
        foreach (var (name, width) in new[] { ("x", 5), ("dy", 4) })
        {
            g.Initializer.Add(new TensorProto { Name = name + "Shape", DataType = 7, Dims = { 2 }, Int64Data = { -1, width } });
            bool interleaved = name == invalid;
            if (interleaved) g.Node.Add(Swap(name, "interleaved"));
            g.Node.Add(Op("Reshape", [interleaved ? "interleaved" : name, name + "Shape"], name + "Rows"));
        }
        g.Node.Add(Op("Transpose", ["xRows"], "transposed"));
        g.Node.Add(Op("MatMul", ["transposed", "dyRows"], "gradient"));
        g.Output.Add(Tensor("gradient", 1, 5, 4));
        return model;
    }

    [Theory]
    [InlineData("filter", null)]
    [InlineData("pool", null)]
    [InlineData("packed", null)]
    [InlineData("packed", "x")]
    [InlineData("packed", "dy")]
    [InlineData("filter", "count")]
    [InlineData("pool", "offset")]
    [InlineData("pool", "origin")]
    [InlineData("pool", "nonlinear")]
    public async Task CompareUnevenAdjointsAgainstFullBatch(string kind, string? invalid)
    {
        const int rows = 7;
        byte[] source = (kind switch
        {
            "packed" => Packed(invalid), "filter" => Filter(invalid), _ => Pooled(invalid)
        }).ToByteArray();
        var key = Convert.ToHexString(SHA256.HashData(source));
        var spec = new CapturedSgdDto("metadata", key, "program", key, "training", false)
        {
            Loss = "loss", Gradients = ["gradient"], CheckpointBytes = 512
        };
        var round = TrainingShardPlanner.FirstRound(1, 1, TrainingShardPlanner.SynchronousSgd, 0, Guid.NewGuid()) with
        {
            ExpectedSamples = rows, ExpectedSourceSha256 = key, ExpectedWorkloadSha256 = key
        };
        var input = Enumerable.Range(0, rows * 15).Select(i => ((i * 13) % 17 - 8) * .125f).ToArray();
        NamedOnnxValue[] feeds = [Input("x", input, rows, 3, 5)];
        var stages = Compiler.CompileSource(source, feeds, 16L << 20, null, 2, default, 3, null, null, gradients: spec);
        if (invalid != null)
        {
            using var enumerator = stages.GetEnumerator();
            Assert.Throws<NotSupportedException>(() => enumerator.MoveNext());
            return;
        }
        var expected = Inference.Run(source, feeds);
        var actual = await SgdMicroBatchTests.MergeAsync(spec, round, source, feeds, stages.ToArray());
        foreach (var output in actual)
        {
            var full = expected[output.Name].AsTensor<float>().ToArray();
            var reduced = Assert.IsType<float[]>(output.Data);
            Assert.Equal(full.Length, reduced.Length);
            for (int i = 0; i < full.Length; i++)
                Assert.InRange(Math.Abs(full[i] - reduced[i]), 0, 1e-6);
        }
    }
}
