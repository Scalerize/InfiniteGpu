using System.Text.Json;
using Google.Protobuf;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class ImagePortSignatureTests
{
    private static ModelProto Decoder(string? format = null)
    {
        var model = Model();
        model.OpsetImport[0].Version = 20;
        model.Graph.Input.Add(Tensor("data", 2, "bytes"));
        model.Graph.Input.Add(Tensor("image", 2, "other"));
        var node = Op("ImageDecoder", ["data"], "picture");
        if (format != null) node.Attribute.Add(new AttributeProto
        {
            Name = "pixel_format", Type = AttributeProto.Types.AttributeType.String, S = ByteString.CopyFromUtf8(format)
        });
        model.Graph.Node.Add(node);
        model.Graph.Node.Add(Op("Identity", ["image"], "unchanged"));
        model.Graph.Output.Add(Tensor("picture", 2, "height", "width", format == "Grayscale" ? 1 : 3));
        model.Graph.Output.Add(Tensor("unchanged", 2, "other"));
        return model;
    }

    private static OnnxSignature Preview(ModelProto model, bool training = false)
    {
        using var stream = new MemoryStream(model.ToByteArray());
        var signature = new OnnxSignatureReader(stream, default).Read(training: training);
        if (!training)
            Assert.Equal(JsonSerializer.Serialize(Parser.GetInputOutputNames(model)), JsonSerializer.Serialize(signature));
        Assert.DoesNotContain(signature.Outputs, p => p.EncodedImage);
        return signature;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("RGB")]
    [InlineData("BGR")]
    [InlineData("Grayscale")]
    public void DirectImagePortIsIndependentOfInputNameAndOtherByteVectors(string? format)
    {
        var model = Decoder(format);
        foreach (var domain in new[] { "", "ai.onnx" })
        {
            model.Graph.Node[0].Domain = model.OpsetImport[0].Domain = domain;
            var signature = Preview(model);
            Assert.True(signature.KernelProfile is { CpuOnly: true });
            Assert.Equal("data", Assert.Single(signature.Inputs, p => p.EncodedImage).Name);
            Assert.DoesNotContain("encodedImage", JsonSerializer.Serialize(signature.Inputs[1]));
            Assert.DoesNotContain(Preview(model, training: true).Inputs, p => p.EncodedImage);
        }
    }

    [Fact]
    public void ConflictingOrIncompleteEvidenceCannotLabelAnInput()
    {
        static void NoImage(ModelProto model) =>
            Assert.DoesNotContain(Preview(model).Inputs, p => p.EncodedImage);

        NoImage(Decoder("RGBA"));
        var model = Decoder();
        model.OpsetImport[0].Version = 19;
        model.Functions.Add(new FunctionProto { OpsetImport = { new OperatorSetIdProto { Version = 20 } } });
        NoImage(model);
        model = Decoder();
        model.Graph.Node[0].Domain = "custom";
        NoImage(model);
        model = Decoder();
        model.Graph.Node[0].Input[0] = "indirect";
        model.Graph.Node.Insert(0, Op("Identity", ["data"], "indirect"));
        NoImage(model);
        model = Decoder();
        model.Graph.Input[0] = Tensor("data", 2, 1, 7);
        NoImage(model);
        model.Graph.Input[0] = Tensor("data", 1, 7);
        NoImage(model);
        model.Graph.Input[0] = Tensor("data", 2, 7);
        model.Graph.Initializer.Add(new TensorProto { Name = "data", DataType = 2, Dims = { 7 }, RawData = ByteString.CopyFrom(new byte[7]) });
        NoImage(model);
        model = Decoder("RGB");
        model.Graph.Node[0].Attribute.Add(model.Graph.Node[0].Attribute[0].Clone());
        NoImage(model);
        model = Decoder();
        model.Graph.Node[0].Output.Add("second");
        NoImage(model);
        model = Decoder();
        var body = new GraphProto { Node = { model.Graph.Node[0] } };
        var outer = Op("If", ["condition"], "picture");
        outer.Attribute.Add(new AttributeProto { Name = "then_branch", G = body });
        model.Graph.Node[0] = outer;
        NoImage(model);
    }
}
