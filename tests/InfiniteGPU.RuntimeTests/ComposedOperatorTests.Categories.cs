using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx.Graph;
using Onnx;
using Xunit;
using Field = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class ComposedOperatorTests
{
    private const string MachineLearning = "ai.onnx.ml";
    private static AttributeProto Labels(string name, params string[] labels) => new()
    {
        Name = name, Type = Field.Strings, Strings = { labels.Select(ByteString.CopyFromUtf8) }
    };

    private static NodeProto Decode(string name, string output, string[] labels, string fallback)
    {
        var node = new NodeProto { Domain = MachineLearning, OpType = name, Input = { "codes" }, Output = { output } };
        if (name == "LabelEncoder") node.Attribute.Add(Labels("classes_strings", labels));
        else
        {
            node.Attribute.Add(Labels("cats_strings", labels));
            node.Attribute.Add(Indices("cats_int64s", 0, 1, 2));
        }
        node.Attribute.Add(Text("default_string", fallback));
        return node;
    }

    private static NodeProto Encode(string input, string[] labels, long[] codes) => new()
    {
        Domain = MachineLearning, OpType = "CategoryMapper", Input = { input }, Output = { "result" },
        Attribute = { Labels("cats_strings", labels), Indices("cats_int64s", codes), Integer("default_int64", -999) }
    };

    private static ModelProto DictionarySource() => new()
    {
        IrVersion = 9,
        OpsetImport = { new OperatorSetIdProto { Version = 20 }, new OperatorSetIdProto { Domain = MachineLearning, Version = 1 } },
        Graph = new GraphProto
        {
            Name = "features", Input = { Port("codes", 7, 5) }, Output = { Port("result", 7, 5) }
        }
    };

    private static IEnumerable<Example> Categories(LibrarySchema schema)
    {
        var model = DictionarySource();
        var graph = model.Graph;
        byte[][] data = [Longs(2, 0, long.MaxValue, 1, -7)];
        string[] labels = ["Aa", "BB", "c0"];
        graph.Node.Add(Decode(schema.Name == "LabelEncoder" ? schema.Name : "CategoryMapper", "words", labels, "other"));
        long[] codes = [long.MinValue, 7, 9007199254740993];
        switch (schema.Name)
        {
            case "RegexFullMatch":
                graph.Node.Add(new NodeProto
                {
                    OpType = schema.Name, Input = { "words" }, Output = { "result" },
                    Attribute = { Text("pattern", "[A-Z][a-z]+") }
                });
                graph.Output[0] = Port("result", 9, 5);
                yield return new(model, data, [[0, 1, 0, 0, 0]]);
                yield break;
            case "StringConcat":
                graph.Node.Add(Decode("CategoryMapper", "suffix", ["1", "2", "3"], "other"));
                graph.Node.Add(new NodeProto
                {
                    OpType = schema.Name, Input = { "words", "suffix" }, Output = { "joined" }
                });
                graph.Node.Add(Encode("joined", ["Aa1", "BB2", "c03"], codes));
                break;
            case "StringNormalizer":
                graph.Node.Add(new NodeProto
                {
                    OpType = schema.Name, Input = { "words" }, Output = { "lower" },
                    Attribute = { Text("case_change_action", "LOWER"), Text("locale", "C") }
                });
                graph.Node.Add(Encode("lower", ["aa", "bb", "c0"], codes));
                break;
            case "StringSplit":
                graph.Node[0] = Decode("CategoryMapper", "words", ["Aa:c0", "BB:c0", "c0:Aa"], "other:BB");
                graph.Node.Add(new NodeProto
                {
                    OpType = schema.Name, Input = { "words" }, Output = { "parts", "counts" },
                    Attribute = { Text("delimiter", ":"), Integer("maxsplit", 1) }
                });
                graph.Node.Add(Encode("parts", labels, codes));
                graph.Output[0] = Port("result", 7, 5, 2);
                graph.Output.Add(Port("counts", 7, 5));
                yield return new(model, data,
                [
                    Longs(codes[2], codes[0], codes[0], codes[2], -999, codes[1], codes[1], codes[2], -999, codes[1]),
                    Longs(2, 2, 2, 2, 2)
                ]);
                yield break;
            case "CategoryMapper":
            case "LabelEncoder":
                graph.Node.Add(Encode("words", labels, codes));
                break;
            default: throw new InvalidDataException();
        }
        yield return new(model, data, [Longs(codes[2], codes[0], -999, codes[1], -999)]);
        if (schema.Name == "LabelEncoder")
        {
            var reverse = DictionarySource();
            reverse.Graph.Node.Add(Decode("CategoryMapper", "words", labels, "other"));
            reverse.Graph.Node.Add(new NodeProto
            {
                Domain = MachineLearning, OpType = schema.Name, Input = { "words" }, Output = { "result" },
                Attribute = { Labels("classes_strings", "c0", "BB", "Aa"), Integer("default_int64", -9) }
            });
            yield return new(reverse, data, [Longs(0, 2, -9, 1, -9)]);
        }
    }

    [Theory]
    [InlineData("repeat")]
    [InlineData("lookup")]
    [InlineData("duplicate")]
    [InlineData("locale")]
    [InlineData("variable")]
    [InlineData("oversized")]
    public void TextRewritesRequireAnExactBoundedMapping(string invalid)
    {
        var schema = LibrarySchemas.Standard.Onnx(OperatorKey.Onnx("", invalid is "repeat" or "lookup" ?
            "RegexFullMatch" : invalid == "locale" ? "StringNormalizer" : "StringSplit", 20))!;
        var model = Categories(schema).Single().Model;
        var nodes = model.Graph.Node;
        switch (invalid)
        {
            case "repeat": nodes[1].Attribute[0].S = ByteString.CopyFromUtf8("a++"); break;
            case "lookup": nodes[1].Attribute[0].S = ByteString.CopyFromUtf8("(?=a)"); break;
            case "duplicate": nodes[0].Attribute[1].Ints[2] = 1; break;
            case "locale": nodes[1].Attribute[1].S = ByteString.CopyFromUtf8("tr"); break;
            case "variable": nodes[0].Attribute[2].S = ByteString.CopyFromUtf8("one"); break;
            case "oversized": nodes[0].Attribute[0].Strings[0] = ByteString.CopyFromUtf8(new string('x', 257)); break;
        }
        var original = model.ToByteArray();
        var failure = Record.Exception(() => new OnnxGraph(model, new Dictionary<string, TensorLayout>(), new(null), default));
        Assert.True(failure is InvalidDataException or NotSupportedException, failure?.ToString() ?? invalid);
        Assert.Equal(original, model.ToByteArray());
    }
}
