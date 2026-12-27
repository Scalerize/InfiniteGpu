using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class FusedRowTests
{
    private static void VerifyProfile(byte[] source, int operators)
    {
        using var stream = new MemoryStream(source);
        var profile = new OnnxSignatureReader(stream, default).Read().KernelProfile;
        Assert.Equal(GraphRequirements.Inspect(ModelProto.Parser.ParseFrom(source)), profile);
        if (operators == 0)
        {
            Assert.Null(profile);
            return;
        }
        Assert.NotNull(profile);
        Assert.Equal(operators, profile.Operators);
        var current = KernelRuntimeDto.Current;
        Assert.True(current.Supports(profile));
        var old = current with { Profile = current.Profile with { Operators = current.Profile.Operators & ~operators } };
        Assert.False(old.Supports(profile));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void QuantizedProfileIsRequiredForConvIntegerAndOptionalForMatMulInteger(bool convolution)
    {
        var fixture = Model();
        var graph = fixture.Graph;
        graph.Input.Add(Tensor("x", 2, convolution ? ["batch", 3, 5, 5] : ["batch", 3]));
        graph.Input.Add(Tensor("w", 2, convolution ? [4, 3, 3, 3] : [3, 4]));
        graph.Node.Add(Op(convolution ? "ConvInteger" : "MatMulInteger", ["x", "w"], "y"));
        graph.Output.Add(Tensor("y", 6, convolution ? ["batch", 4, 3, 3] : ["batch", 4]));
        VerifyProfile(fixture.ToByteArray(), convolution ? KernelProfileDto.Quantized : 0);
    }

    [Theory]
    [InlineData(MicrosoftDomain, true)]
    [InlineData("ai.onnx", false)]
    [InlineData("", false)]
    [InlineData("Com.Microsoft", false)]
    [InlineData("vendor", false)]
    public void StreamedDomainAfterOpOrAttributesHasTheSameMeaning(string domain, bool specialized)
    {
        foreach (int position in new[] { 0, 1, 2 })
        {
            var node = Message(writer =>
            {
                void Domain(string value) => Field(writer, NodeProto.DomainFieldNumber, ByteString.CopyFromUtf8(value));
                // Singular fields in a protobuf can occur several times. Only
                // the last value matters, as in the generated NodeProto parser.
                Domain(specialized ? "" : MicrosoftDomain);
                if (position == 0) Domain(domain);
                Field(writer, NodeProto.OpTypeFieldNumber, ByteString.CopyFromUtf8("Gelu"));
                if (position == 1) Domain(domain);
                Field(writer, NodeProto.AttributeFieldNumber, Text("approximate", "none").ToByteString());
                if (position == 2) Domain(domain);
                Field(writer, NodeProto.InputFieldNumber, ByteString.CopyFromUtf8("x"));
                Field(writer, NodeProto.OutputFieldNumber, ByteString.CopyFromUtf8("y"));
            });
            var graph = Message(writer =>
            {
                Field(writer, GraphProto.OutputFieldNumber, Tensor("y", 1, "batch", 4).ToByteString());
                Field(writer, GraphProto.NodeFieldNumber, node);
                Field(writer, GraphProto.InputFieldNumber, Tensor("x", 1, "batch", 4).ToByteString());
            });
            var model = Message(writer => Field(writer, ModelProto.GraphFieldNumber, graph));
            VerifyProfile(model.ToByteArray(), specialized ? KernelProfileDto.SpecializedShapes : 0);
        }

        static ByteString Message(Action<CodedOutputStream> emit)
        {
            using var stream = new MemoryStream();
            using (var writer = new CodedOutputStream(stream, leaveOpen: true)) emit(writer);
            return ByteString.CopyFrom(stream.ToArray());
        }

        static void Field(CodedOutputStream writer, int field, ByteString bytes)
        {
            writer.WriteTag(field, WireFormat.WireType.LengthDelimited);
            writer.WriteBytes(bytes);
        }
    }

    [Fact]
    public void FunctionDefaultsAndSparseConstantsCannotLoseARequirement()
    {
        var model = Model();
        var inner = Op("Gelu", ["x"], "y");
        inner.Domain = MicrosoftDomain;
        var definition = new FunctionProto { Name = "f" };
        model.Functions.Add(definition);
        definition.AttributeProto.Add(new AttributeProto { Name = "body", G = new GraphProto { Node = { inner } } });
        const int flags = KernelProfileDto.SpecializedShapes | KernelProfileDto.LocalFunctions;
        VerifyProfile(model.ToByteArray(), flags);
        var data = new SparseTensorProto { Values = new TensorProto { DataType = 16 } };
        foreach (var attribute in new[]
        {
            new AttributeProto { Name = "table", SparseTensor = data },
            new AttributeProto { Name = "tables", SparseTensors = { data } }
        })
        {
            definition.AttributeProto.Add(attribute);
            data.Values.DataType = 16;
            VerifyProfile(model.ToByteArray(), flags | KernelProfileDto.BFloat16);
            data.Values.DataType = 1;
            VerifyProfile(model.ToByteArray(), flags);
            definition.AttributeProto.RemoveAt(1);
        }
        inner.Domain = "";
        VerifyProfile(model.ToByteArray(), KernelProfileDto.LocalFunctions);
    }
}
