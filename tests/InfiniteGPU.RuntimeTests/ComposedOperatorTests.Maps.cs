using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.TestHost;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class ComposedOperatorTests
{
    private static TypeProto MapType(ScalarType key) => new()
    {
        MapType = new()
        {
            KeyType = (int)key,
            ValueType = new() { TensorType = new() { ElemType = (int)ScalarType.Float32 } }
        }
    };

    private static ModelElement Key(long key) => new(new ScalarValue(key));
    private static ModelElement Number(float value) => new(new ScalarValue((double)value));

    [Fact]
    public void MapBoundariesPreserveLabelsAndMatchTheNativeModel()
    {
        var proof = new SignatureEvidence();
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        foreach (string op in new[] { "CastMap", "DictVectorizer", "ZipMap" })
        {
            var schema = LibrarySchemas.Standard.Onnx(new(MachineLearning, op, 1))!;
            proof.Verify(schema, () =>
            {
                var model = Model(schema);
                var node = model.Graph.Node.Single();
                node.Input.Add("x");
                node.Output.Add("y");
                bool zip = op == "ZipMap";
                var key = op == "DictVectorizer" ? ScalarType.String : ScalarType.Int64;
                if (zip)
                {
                    node.Attribute.Add(Indices("classlabels_int64s", long.MaxValue, -1, 0));
                    model.Graph.Input.Add(Port("x", 1, 2, 3));
                    model.Graph.Output.Add(new ValueInfoProto
                    {
                        Name = "y", Type = new() { SequenceType = new() { ElemType = MapType(key) } }
                    });
                }
                else
                {
                    if (op == "CastMap")
                    {
                        node.Attribute.Add(Text("map_form", "SPARSE"));
                        node.Attribute.Add(Integer("max_map", 4));
                    }
                    else node.Attribute.Add(Labels("string_vocabulary", "β", "x", "β", "A"));
                    model.Graph.Input.Add(new ValueInfoProto { Name = "x", Type = MapType(key) });
                    model.Graph.Output.Add(Port("y", 1, 1, 4));
                }

                byte[] original = model.ToByteArray();
                var plan = OnnxOperations.BindFeatures(node, 1, key, ScalarType.Float32);
                Assert.Equal(original, model.ToByteArray());
                using var session = new InferenceSession(original, options);
                if (zip)
                {
                    float[] scores = [.125f, .5f, .375f, .25f, .75f, 0];
                    using var outputs = session.Run(new[]
                    {
                        NamedOnnxValue.CreateFromTensor("x", new DenseTensor<float>(scores, [2, 3]))
                    });
                    var expected = outputs.Single().AsEnumerable<NamedOnnxValue>().ToArray();
                    var actual = CollectionMath.LabelRows(plan, scores, [2, 3]);
                    Assert.Equal(expected.Length, actual.Length);
                    for (int i = 0; i < actual.Length; i++)
                    {
                        var row = expected[i].AsDictionary<long, float>();
                        Assert.Equal(row.Count, actual[i].Entries.Length);
                        foreach (var (label, score) in actual[i].Entries)
                            Assert.Equal(row[label.Numeric.Integer], (float)score.Numeric.Real);
                    }
                    proof.Features(schema, plan, actual.ToArray());
                    return;
                }

                NamedOnnxValue input;
                CollectionValue map;
                if (key == ScalarType.Int64)
                {
                    var values = new Dictionary<long, float> { [3] = 4, [0] = 5, [68] = -1 };
                    map = new(CollectionKind.Map, [.. values.Select(p => new ModelEntry(Key(p.Key), Number(p.Value)))]);
                    input = NamedOnnxValue.CreateFromMap("x", values);
                }
                else
                {
                    var values = new Dictionary<string, float> { ["A"] = 4, ["β"] = 2, ["a"] = 8 };
                    map = new(CollectionKind.Map, [.. values.Select(p => new ModelEntry(new(p.Key), Number(p.Value)))]);
                    input = NamedOnnxValue.CreateFromMap("x", values);
                }
                using var output = session.Run(new[] { input });
                var expectedRow = output.Single().AsTensor<float>();
                var result = CollectionMath.Vectorize(plan, map);
                Assert.Equal(new[] { 1, result.Items.Length }, expectedRow.Dimensions.ToArray());
                Assert.Equal(expectedRow.ToArray(), result.Items.Select(x => (float)x.Numeric.Real).ToArray());
                proof.Features(schema, plan, result);
            });
        }
        proof.Complete(nameof(MapBoundariesPreserveLabelsAndMatchTheNativeModel));
    }

    [Fact]
    public void LabelsPreserveUnicodeAndRejectInvalidUtf16()
    {
        const string label = "A\U00010400β\u0301";
        Assert.Equal(label, new ModelElement(label).Text);
        Assert.Throws<NotSupportedException>(() => new ModelElement("a\uD800x"));
        Assert.Throws<NotSupportedException>(() => new ModelElement("\uDC00"));
        Assert.Throws<NotSupportedException>(() => new ModelElement("a\0b"));
        Assert.Throws<NotSupportedException>(() => new ModelElement(new string('x', TextValue.MaximumCharacters + 1)));
        Assert.Throws<NotSupportedException>(() => new TextValue(label));
    }

    [Fact]
    public void ProjectionValidatesKeyOrderingCastAndRaggedRows()
    {
        var node = new NodeProto { Domain = MachineLearning, OpType = "CastMap", Input = { "x" }, Output = { "y" } };
        node.Attribute.Add(Text("cast_to", "TO_INT64"));
        var cast = OnnxOperations.BindFeatures(node, 3, ScalarType.Int64, ScalarType.String);
        var map = new CollectionValue(CollectionKind.Map, [new(Key(long.MaxValue), new("11")),
            new(Key(long.MinValue), new("9007199254740993")), new(Key(0), new("-22"))]);
        Assert.Equal(new long[] { 9007199254740993L, -22, 11 },
            CollectionMath.Vectorize(cast, map).Items.Select(v => v.Numeric.Integer).ToArray());
        node.Attribute.Add(Text("map_form", "SPARSE"));
        var sparse = OnnxOperations.BindFeatures(node, 1, ScalarType.Int64, ScalarType.String);
        Assert.Throws<NotSupportedException>(() => CollectionMath.Vectorize(sparse, map));
        node.Attribute.Add(Integer("max_map", CollectionValue.Limit + 1L));
        Assert.Throws<NotSupportedException>(() => OnnxOperations.BindFeatures(node, 1, ScalarType.Int64, ScalarType.String));
        node.Attribute.Clear();
        node.OpType = "ZipMap";
        node.Attribute.Add(Labels("classlabels_strings", "a", "a"));
        Assert.Throws<NotSupportedException>(() => OnnxOperations.BindFeatures(node, 1, ScalarType.String, ScalarType.Float32));
        node.Attribute.Clear();
        node.Attribute.Add(Labels("classlabels_strings", "a", "A"));
        var zip = OnnxOperations.BindFeatures(node, 1, ScalarType.String, ScalarType.Float32);
        Assert.Throws<NotSupportedException>(() => CollectionMath.LabelRows(zip, [1, 2], [1, 1, 2]));
        Assert.Throws<NotSupportedException>(() => CollectionMath.LabelRows(zip, [1], [1]));
        Assert.Equal("A", CollectionMath.LabelRows(zip, [1, 2], [2])[0].Entries[1].Key.Text);
    }
}
