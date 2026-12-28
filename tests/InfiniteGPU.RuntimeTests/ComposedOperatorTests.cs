using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.Onnx.Graph;
using InfiniteGPU.Runtime;
using InfiniteGPU.TestHost;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Field = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class ComposedOperatorTests(ITestOutputHelper log)
{
    private sealed record Example(ModelProto Model, byte[][] Inputs, byte[][] Expected);
    private static byte[] Floats(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Longs(params long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static AttributeProto Real(string name, float value) => new() { Type = Field.Float, Name = name, F = value };
    private static AttributeProto Values(string name, params float[] values) =>
        new() { Name = name, Type = Field.Floats, Floats = { values } };
    private static AttributeProto Integer(string name, long value) => new() { Name = name, Type = Field.Int, I = value };
    private static AttributeProto Indices(string name, params long[] values) =>
        new() { Name = name, Type = Field.Ints, Ints = { values } };
    private static AttributeProto Text(string name, string text) =>
        new() { Name = name, Type = Field.String, S = ByteString.CopyFromUtf8(text) };

    private static ValueInfoProto Port(string name, int type, params long[] dimensions)
    {
        var tensor = new TypeProto.Types.Tensor { ElemType = type, Shape = new() };
        foreach (long axis in dimensions) tensor.Shape.Dim.Add(new TensorShapeProto.Types.Dimension { DimValue = axis });
        return new() { Name = name, Type = new() { TensorType = tensor } };
    }

    private static ModelProto Model(LibrarySchema schema, int standard = 18) => new()
    {
        IrVersion = 9,
        OpsetImport =
        {
            new OperatorSetIdProto { Version = standard },
            new OperatorSetIdProto { Domain = schema.Domain, Version = schema.Since!.Value }
        },
        Graph = new GraphProto
        {
            Name = "composition", Node = { new NodeProto { Domain = schema.Domain, OpType = schema.Name } }
        }
    };

    [Fact]
    public void EveryCompositionUsesTheCommonProgramAndKeepsTheOriginalPorts()
    {
        var proof = new SignatureEvidence();
        int mapped = 0;
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        foreach (var schema in LibrarySchemas.Standard.EnumerateSignatures())
        {
            if (OnnxOperations.AdapterName(schema)?.StartsWith("Program_", StringComparison.Ordinal) != true) continue;
            if (schema is { Domain: "ai.onnx.preview.training", Name: "Gradient" }) continue; // Needs an enclosing graph.
            proof.Verify(schema, () =>
            {
                bool training = schema.Domain == "ai.onnx.preview.training";
                log.WriteLine("{0} {1} {2}", schema.Domain, schema.Name, schema.Since);
                var engine = proof.For(schema);
                foreach (var sample in training ? Updates(schema) : Tabular(schema))
                {
                    var source = sample.Model;
                    var original = source.ToByteArray();
                    var graph = new OnnxGraph(source, new Dictionary<string, TensorLayout>(), new(null), default);
                    Assert.Equal(original, source.ToByteArray());
                    Assert.All(graph.Nodes, step =>
                    {
                        Assert.Equal("", step.Operator.Domain);
                        Assert.True(step.Semantics != null, $"Missing {step.Operator.Name} while expanding {schema.Name}");
                    });
                    var binding = Assert.IsType<RegionBinding>(RegionBinding.TryBind(graph, 1 << 20, default));
                    Region program = binding.Program;
                var feeds = sample.Inputs;
                if (schema.Name == "ArrayFeatureExtractor")
                {
                    Assert.Equal("columns", binding.Inputs[^1].Name);
                    feeds = [.. feeds, Longs(source.Graph.Initializer.Single().Int64Data.ToArray())];
                }
                Assert.Equal(feeds.Length, program.InputCount);
                    var emitted = Assert.IsType<ModelProto>(RegionExecutable.Build(graph, binding, default));
                    Assert.Equal(source.Graph.Output.Select(p => p.Name), emitted.Graph.Output.Select(p => p.Name));
                    if (!training)
                        for (int i = 0; i < sample.Expected.Length; ++i)
                            Compare(sample.Expected[i], OnnxRevisionTests.RunOriginal(source, program, sample.Inputs, options, i),
                                source.Graph.Output[i].Type.TensorType.ElemType);
                    var values = engine.Execute(program, feeds, default, default).Tensors;
                    Assert.Equal(sample.Expected.Length, values.Length);
                    for (int i = 0; i < values.Length; ++i)
                        Compare(sample.Expected[i], values[i], source.Graph.Output[i].Type.TensorType.ElemType);

                    var invalid = source.Clone();
                    invalid.Graph.Node[0].Attribute.Add(Integer("unrecognized_parameter", 1));
                    var error = Record.Exception(() =>
                        new OnnxGraph(invalid, new Dictionary<string, TensorLayout>(), new(null), default));
                    Assert.True(error is InvalidDataException or NotSupportedException, error?.ToString() ?? "Unrecognized option accepted.");
                }
            });
            mapped++;
        }
        proof.Complete(nameof(ComposedOperatorTests));
        Assert.Equal(28, mapped);
    }

    private static void Compare(byte[] expected, byte[] actual, int type)
    {
        if (type is 6 or 7 or 9) { Assert.Equal(expected, actual); return; }
        Assert.Equal(1, type);
        Assert.Equal(expected.Length, actual.Length);
        var reference = MemoryMarshal.Cast<byte, float>(expected);
        var observed = MemoryMarshal.Cast<byte, float>(actual);
        for (int i = 0; i < reference.Length; i++)
            Assert.True(Math.Abs(reference[i] - observed[i]) <= 1e-5f + 2e-5f * Math.Abs(reference[i]),
                $"At {i} expected {reference[i]} observed {observed[i]}");
    }

    private static IEnumerable<Example> Tabular(LibrarySchema schema)
    {
        if (schema.Name is "RegexFullMatch" or "StringConcat" or "StringSplit" or "StringNormalizer" or
            "CategoryMapper" || schema is { Name: "LabelEncoder", Since: 1 })
        {
            foreach (var category in Categories(schema)) yield return category;
            yield break;
        }
        if (schema.Name == "TfIdfVectorizer")
        {
            foreach (var transform in TermFrequency(schema)) yield return transform;
            yield break;
        }
        var model = Model(schema);
        var graph = model.Graph;
        var source = graph.Node.Single();
        source.Input.Add("x");
        source.Output.Add("y");
        graph.Input.Add(Port("x", 1, 2, 3));
        graph.Output.Add(Port("y", 1, 2, 3));
        var input = Floats(-3, 0, 4, 2, -2, 7);
        switch (schema.Name)
        {
            case "ArrayFeatureExtractor":
            case "SVMClassifier":
            case "SVMRegressor":
            case "TreeEnsemble":
            case "TreeEnsembleClassifier":
            case "TreeEnsembleRegressor":
                foreach (var item in Estimators(schema)) yield return item;
                break;
            case "Binarizer":
                source.Attribute.Add(Real("threshold", 2));
                yield return new(model, [input], [Floats(0, 0, 1, 0, 0, 1)]);
                break;
            case "Imputer":
                source.Attribute.Add(Values("imputed_value_floats", -7, 9, 8));
                source.Attribute.Add(Real("replaced_value_float", float.NaN));
                yield return new(model, [Floats(-3, float.NaN, 4, float.NaN, -2, float.NaN)],
                    [Floats(-3, 9, 4, -7, -2, 8)]);
                break;
            case "Scaler":
                source.Attribute.Add(Values("offset", -1, 0, 2));
                source.Attribute.Add(Values("scale", 2, -1, .5f));
                yield return new(model, [input], [Floats(-4, 0, 1, 6, 2, 2.5f)]);
                break;
            case "Normalizer":
                yield return new(model, [Floats(-1, -3, -2, -3, 0, -4)], [Floats(1, 3, 2, -3, 0, -4)]);
                source.Attribute.Add(Text("norm", "L1"));
                yield return new(model, [Floats(-3, 0, 1, 0, 0, 0)], [Floats(-.75f, 0, .25f, 0, 0, 0)]);
                source.Attribute[0] = Text("norm", "L2");
                yield return new(model, [Floats(-3, 0, 4, 0, 0, 0)], [Floats(-.6f, 0, .8f, 0, 0, 0)]);
                break;
            case "FeatureVectorizer":
                source.Input.Add("z");
                graph.Input.Add(Port("z", 1, 2, 1));
                source.Attribute.Add(Indices("inputdimensions", 3, 1));
                graph.Output[0] = Port("y", 1, 2, 4);
                yield return new(model, [input, Floats(.5f, -.5f)], [Floats(-3, 0, 4, .5f, 2, -2, 7, -.5f)]);
                break;
            case "LinearRegressor":
                source.Attribute.Add(Integer("targets", 2));
                source.Attribute.Add(Values("coefficients", 1, 0, -1, 1, -2, 0));
                source.Attribute.Add(Values("intercepts", 2, -1));
                graph.Output[0] = Port("y", 1, 2, 2);
                yield return new(model, [input], [Floats(-5, -4, -3, 5)]);
                break;
            case "LinearClassifier":
                source.Output.Add("scores");
                source.Attribute.Add(Indices("classlabels_ints", 0, 1, 2));
                source.Attribute.Add(Values("coefficients", 1, 0, -1, 1, -2, 0, 0, 1, 1));
                source.Attribute.Add(Values("intercepts", 2, -1, -1));
                graph.Output[0] = Port("y", 7, 2);
                graph.Output.Add(Port("scores", 1, 2, 3));
                yield return new(model, [input], [Longs(2, 1), Floats(-5, -4, 3, -3, 5, 4)]);
                break;
            case "OneHotEncoder":
                graph.Input[0] = Port("x", 7, 2, 3);
                graph.Output[0] = Port("y", 1, 2, 3, 3);
                source.Attribute.Add(Indices("cats_int64s", -3, 4, 7));
                var example = new Example(model, [Longs(-3, 0, 4, 2, -3, 7)],
                    [Floats(1, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1)]);
                yield return example;
                model.OpsetImport[0].Version = 12;
                yield return example;
                break;
            case "LabelEncoder":
                source.Attribute.Add(Values("keys_floats", 0, 4, -2));
                source.Attribute.Add(Values("values_floats", -1, 8, 2));
                source.Attribute.Add(Real("default_float", 1.25f));
                yield return new(model, [input], [Floats(1.25f, -1, 8, 1.25f, 2, 1.25f)]);
                break;
            default: throw new InvalidDataException(schema.Name);
        }
    }
}
