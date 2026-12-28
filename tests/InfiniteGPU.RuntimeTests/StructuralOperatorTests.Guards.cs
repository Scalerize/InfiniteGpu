using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx.Graph;
using Onnx;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class StructuralOperatorTests
{
    [Fact]
    public void IndicesAreCheckedWithoutCopyingOrReorderingTheOriginal()
    {
        object first = new(), last = new(), other = new();
        var values = new TensorSequence<object>([first, last]);
        var inserted = values.Insert(other, -1);
        Assert.Same(first, values.At(-2));
        Assert.Same(last, values.At(-1));
        Assert.Same(other, inserted.At(1));
        Assert.Same(first, inserted.Erase(-1).At(0));
        Assert.Same(last, inserted.Erase(0).At(-1));
        Assert.Same(other, values.Insert(other, -2).At(0));
        Assert.Same(other, values.Insert(other, 2).At(2));
        Assert.Throws<InvalidDataException>(() => values.Insert(other, long.MinValue));
        Assert.Throws<InvalidDataException>(() => values.At(long.MaxValue));
        Assert.Throws<InvalidDataException>(() => values.Erase(2));
        Assert.Throws<InvalidDataException>(() => new TensorSequence<object>([]).Erase());
        var full = new TensorSequence<object>([.. Enumerable.Repeat(first, TensorSequence<object>.Limit)]);
        Assert.Throws<InvalidDataException>(() => full.Insert(other));
        Assert.Equal(2, values.Count);
    }

    private static ModelProto Read(ModelProto model) => new OnnxEnvelope(false, false, default).Read(model.ToByteArray());

    [Fact]
    public void InternalDeclarationsAreVerifiedAndNeverExposed()
    {
        var collection = Examples("SequenceConstruct", 11).First().Model;
        var seq = new ValueInfoProto
        {
            Name = "seq", Type = new() { SequenceType = new() { ElemType = FloatPort("", 2).Type } }
        };
        collection.Graph.ValueInfo.Add(seq);
        Assert.Empty(Read(collection).Graph.ValueInfo);
        collection.Graph.Output.Add(seq);
        Assert.Throws<NotSupportedException>(() => Read(collection));
        collection.Graph.Output.RemoveAt(1);
        seq.Type.SequenceType.ElemType.TensorType.ElemType = 7;
        Assert.Throws<InvalidDataException>(() => Read(collection));

        var option = Examples("Optional", 15).First().Model;
        var declaration = new ValueInfoProto
        {
            Name = "value", Type = new() { OptionalType = new() { ElemType = FloatPort("", 2).Type } }
        };
        option.Graph.ValueInfo.Add(declaration);
        Assert.Empty(Read(option).Graph.ValueInfo);
        option.Graph.Input.Add(declaration);
        Assert.Throws<NotSupportedException>(() => Read(option));
        option.Graph.Input.RemoveAt(2);
        declaration.Type.OptionalType.ElemType = seq.Type;
        Assert.Throws<InvalidDataException>(() => Read(option));
    }

    [Theory]
    [InlineData("nonconstant")]
    [InlineData("default")]
    [InlineData("negative")]
    [InlineData("positive")]
    [InlineData("collision")]
    [InlineData("mixed")]
    [InlineData("leak")]
    [InlineData("extra")]
    [InlineData("operator")]
    [InlineData("repeated")]
    public void InvalidPositionsAndUnboundContainersAreRejected(string kind)
    {
        var model = Examples("SequenceConstruct", 11).First().Model;
        var graph = model.Graph;
        switch (kind)
        {
            case "nonconstant": graph.Initializer.Clear(); goto case "default";
            case "default":
                var index = FloatPort("last");
                index.Type.TensorType.ElemType = 7;
                graph.Input.Add(index);
                break;
            case "negative": graph.Initializer[0].Int64Data[0] = -3; break;
            case "positive": graph.Initializer[0].Int64Data[0] = 2; break;
            case "collision": graph.Node[0].Output[0] = "x"; break;
            case "mixed": graph.Input[1].Type.TensorType.ElemType = 7; break;
            case "leak": graph.Output.Add(FloatPort("seq", 2)); break;
            case "extra": graph.Node[1].Attribute.Add(Int("axis", 0)); break;
            case "operator": graph.Node[1] = Op("Identity", "out", "seq"); break;
            case "repeated": graph.Node.Add(graph.Node[0].Clone()); break;
            default: throw new InvalidOperationException();
        }
        var error = Record.Exception(() => Read(model));
        Assert.True(error is InvalidDataException or NotSupportedException,
            error?.ToString() ?? "Unbounded or malformed sequence accepted.");
    }

    [Fact]
    public void NoCaptureOrStatefulExpansionInAMap()
    {
        var model = Examples("SequenceMap", 17).First().Model;
        var body = model.Graph.Node[1].Attribute[0].G;
        body.Node[0].Input[0] = "x";
        Assert.Throws<NotSupportedException>(() => Read(model));
        body.Node[0].Input[0] = "left";
        body.Node[0].OpType = "RandomUniformLike";
        Assert.Throws<NotSupportedException>(() => Read(model));

        var empty = Examples("OptionalHasElement", 15).Skip(1).First().Model;
        empty.Graph.Node[1] = Op("OptionalGetElement", "value2", "value");
        Assert.Throws<InvalidDataException>(() => Read(empty));
    }
}
