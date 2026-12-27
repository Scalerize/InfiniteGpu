using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class LocalFunctionTests
{
    private static ModelProto Compose()
    {
        var model = Model("composed");
        model.OpsetImport.Add(new OperatorSetIdProto { Domain = "org.example", Version = 1 });
        var op = Op("LeakyRelu", ["arg"], "activated");
        op.Attribute.Add(new AttributeProto { Type = AttributeProto.Types.AttributeType.Float,
            Name = "alpha", RefAttrName = "slope" });
        model.Functions.Add(new FunctionProto
        {
            Name = "CustomGate", Domain = "org.example", Input = { "arg" }, Output = { "result" },
            OpsetImport = { new OperatorSetIdProto { Version = 17 } },
            AttributeProto = { new AttributeProto { Name = "slope", Type = AttributeProto.Types.AttributeType.Float, F = .2f } },
            Node = { op, Op("Add", ["activated", "arg"], "result") }
        });
        model.Graph.Input.Add(Tensor("data", 1, "batch", 3));
        model.Graph.Output.Add(Tensor("answer", 1, "batch", 3));
        var one = Op("CustomGate", ["data"], "__ig_local_0");
        var two = Op("CustomGate", ["__ig_local_0"], "answer");
        one.Domain = two.Domain = "org.example";
        two.Attribute.Add(new AttributeProto { Name = "slope", Type = AttributeProto.Types.AttributeType.Float, F = .5f });
        model.Graph.Node.Add(one);
        model.Graph.Node.Add(two);
        return model;
    }

    [Fact]
    public void ExpandsDefaultsCallAttributesAndPrivateNamesBeforeExecution()
    {
        var model = Compose().ToByteArray();
        var admission = new ExecutionAdmission(model, 1 << 20, 1 << 16, default);
        var graph = ModelProto.Parser.ParseFrom(admission.Executable);
        Assert.Empty(graph.Functions);
        Assert.Equal(4, graph.Graph.Node.Count);
        Assert.Equal(.2f, graph.Graph.Node[0].Attribute.Single().F);
        Assert.Equal(.5f, graph.Graph.Node[2].Attribute.Single().F);
        var feeds = new[] { Input("data", new[] { -10f, 0f, 4f }, 1, 3) };
        admission.Verify(feeds, default);
        var stages = Compiler.Compile(model, feeds, 1 << 20, 2);
        var actual = Inference.Compare(admission.Executable, stages, feeds);
        Assert.Equal(new[] { -18f, 0f, 16f }, actual["answer"].AsTensor<float>().ToArray());
    }

    [Fact]
    public void RecursiveUnknownAndShadowedOperatorsAreRejected()
    {
        var recursive = Compose();
        var body = recursive.Functions.Single();
        body.Node[0].OpType = body.Name;
        body.Node[0].Domain = body.Domain;
        body.Node[0].Attribute.Clear();
        Assert.Throws<InvalidDataException>(() => Parser.Deserialize(recursive.ToByteArray()));
        var shadow = Compose();
        shadow.Functions[0].Domain = "";
        Assert.Throws<InvalidDataException>(() => Parser.Deserialize(shadow.ToByteArray()));
        var unknown = Compose();
        unknown.Functions[0].Node[0].Domain = "custom.native";
        Assert.Throws<NotSupportedException>(() => new ExecutionAdmission(unknown.ToByteArray(), 1 << 20, 1 << 16, default));
    }
}
