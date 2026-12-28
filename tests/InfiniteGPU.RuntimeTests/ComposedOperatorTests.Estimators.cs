using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx.Graph;
using Onnx;
using Xunit;
using Field = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class ComposedOperatorTests
{
    private static IEnumerable<Example> Estimators(LibrarySchema schema)
    {
        if (schema.Name.StartsWith("TreeEnsemble", StringComparison.Ordinal))
        {
            yield return Trees(schema);
            yield break;
        }

        var model = Model(schema);
        var graph = model.Graph;
        var source = graph.Node.Single();
        source.Input.Add("x");
        source.Output.Add("y");
        graph.Input.Add(Port("x", 1, 2, 3));
        var input = Floats(-3, 0, 4, 2, -2, 7);
        if (schema.Name == "ArrayFeatureExtractor")
        {
            source.Input.Add("columns");
            graph.Initializer.Add(new TensorProto
            {
                Name = "columns", DataType = 7, Dims = { 3 }, Int64Data = { 2, 0, 2 }
            });
            graph.Output.Add(Port("y", 1, 2, 3));
            yield return new(model, [input], [Floats(4, -3, 4, 7, 2, 7)]);
            var integers = model.Clone();
            integers.Graph.Input[0].Type.TensorType.ElemType = 7;
            integers.Graph.Output[0].Type.TensorType.ElemType = 7;
            yield return new(integers, [Longs(-3, 0, 4, 2, -2, long.MaxValue)],
                [Longs(4, -3, 4, long.MaxValue, 2, long.MaxValue)]);
            var small = model.Clone();
            small.Graph.Input[0].Type.TensorType.ElemType = 6;
            small.Graph.Output[0].Type.TensorType.ElemType = 6;
            yield return new(small, [Ints(-3, 0, 4, 2, -2, int.MinValue)],
                [Ints(4, -3, 4, int.MinValue, 2, int.MinValue)]);
            yield break;
        }
        source.Attribute.Add(Values("kernel_params", 0, 0, 0));
        source.Attribute.Add(Values("rho", .25f));
        if (schema.Name == "SVMClassifier")
        {
            source.Output.Add("scores");
            graph.Output.Add(Port("y", 7, 2));
            graph.Output.Add(Port("scores", 1, 2, 3));
            source.Attribute.Add(Indices("classlabels_ints", 0, 1, 2));
            source.Attribute.Add(Values("coefficients", 0, 0, 1, -2, 0, 0, 1, 1, 0));
            yield return new(model, [input], [Longs(1, 0), Floats(4.25f, 6.25f, -2.75f, 7.25f, -3.75f, .25f)]);
            yield break;
        }

        graph.Output.Add(Port("y", 1, 2, 1));
        source.Attribute.Add(Integer("n_supports", 0));
        source.Attribute.Add(Values("coefficients", 1, 2, -1));
        yield return new(model, [input], [Floats(-6.75f, -8.75f)]);
        foreach (string kernel in new[] { "LINEAR", "POLY", "RBF", "SIGMOID" })
        {
            var next = model.Clone();
            var a = next.Graph.Node[0].Attribute;
            a.Clear();
            a.Add(Text("kernel_type", kernel));
            a.Add(Values("kernel_params", .125f, .5f, 2));
            a.Add(Integer("n_supports", 1));
            a.Add(Values("support_vectors", 1, 0, 0));
            a.Add(Values("coefficients", 2));
            a.Add(Values("rho", -.25f));
            var expected = kernel switch
            {
                "LINEAR" => Floats(-6.25f, 3.75f),
                "POLY" => Floats(-.21875f, .875f),
                "RBF" => Floats(2 * MathF.Exp(-4) - .25f, 2 * MathF.Exp(-6.75f) - .25f),
                _ => Floats(2 * MathF.Tanh(.125f) - .25f, 2 * MathF.Tanh(.75f) - .25f)
            };
            yield return new(next, [input], [expected]);
        }
    }

    private static Example Trees(LibrarySchema schema)
    {
        var model = Model(schema);
        var graph = model.Graph;
        var source = graph.Node[0];
        source.Input.Add("x");
        source.Output.Add("y");
        var a = source.Attribute;
        graph.Input.Add(Port("x", 1, 4, 3));
        var input = Floats(-3, 0, 4, 2, -2, 7, float.NaN, 1, 5, 0, 2, 1);
        bool classifier = schema.Name == "TreeEnsembleClassifier";
        if (!classifier)
        {
            graph.Output.Add(Port("y", 1, 4, 1));
            a.Add(Integer("n_targets", 1));
        }
        if (schema.Name == "TreeEnsemble")
        {
            a.Add(Indices("nodes_featureids", 0));
            a.Add(Indices("nodes_truenodeids", 0));
            a.Add(Indices("nodes_trueleafs", 1));
            a.Add(Indices("nodes_falsenodeids", 1));
            a.Add(Indices("nodes_falseleafs", 1));
            a.Add(Indices("nodes_missing_value_tracks_true", 1));
            a.Add(new AttributeProto
            {
                Name = "nodes_modes", Type = Field.Tensor, T = new TensorProto
                {
                    DataType = 2, Dims = { 1 }, RawData = ByteString.CopyFrom(new byte[] { 0 })
                }
            });
            a.Add(Vector("nodes_splits", 0));
            a.Add(Indices("tree_roots", 0));
            a.Add(Indices("leaf_targetids", 0, 0));
            a.Add(Vector("leaf_weights", 2, -6));
            return new(model, [input], [Floats(2, -6, 2, 2)]);
        }

        a.Add(Indices("nodes_treeids", 0, 0, 0));
        a.Add(Indices("nodes_featureids", 0, 0, 0));
        a.Add(Indices("nodes_nodeids", 0, 1, 2));
        a.Add(Indices("nodes_truenodeids", 1, 0, 0));
        a.Add(Indices("nodes_falsenodeids", 2, 0, 0));
        a.Add(Indices("nodes_missing_value_tracks_true", 1, 0, 0));
        a.Add(new AttributeProto
        {
            Name = "nodes_modes", Type = Field.Strings,
            Strings = { ByteString.CopyFromUtf8("BRANCH_LEQ"), ByteString.CopyFromUtf8("LEAF"), ByteString.CopyFromUtf8("LEAF") }
        });
        a.Add(schema.Since == 3 ? Vector("nodes_values_as_tensor", 0, 0, 0) : Values("nodes_values", 0, 0, 0));
        if (classifier)
        {
            source.Output.Add("scores");
            graph.Output.Add(Port("y", 7, 4));
            graph.Output.Add(Port("scores", 1, 4, 3));
            a.Add(Indices("classlabels_int64s", 10, 22, 25));
            a.Add(Indices("class_ids", 0, 1, 2, 0, 1, 2));
            a.Add(Indices("class_treeids", 0, 0, 0, 0, 0, 0));
            a.Add(Indices("class_nodeids", 1, 1, 1, 2, 2, 2));
            a.Add(Values("class_weights", -1, 3, 2, 4, 2, 0));
            return new(model, [input], [Longs(22, 10, 22, 22), Floats(-1, 3, 2, 4, 2, 0, -1, 3, 2, -1, 3, 2)]);
        }

        a.Add(Indices("target_ids", 0, 0));
        a.Add(Indices("target_treeids", 0, 0));
        a.Add(Indices("target_nodeids", 1, 2));
        a.Add(Values("base_values", .25f));
        a.Add(Values("target_weights", 2, -6));
        return new(model, [input], [Floats(2.25f, -5.75f, 2.25f, 2.25f)]);

        static AttributeProto Vector(string name, params float[] values) => new()
        {
            Name = name, Type = Field.Tensor, T = new TensorProto
            {
                DataType = 1, Dims = { values.Length }, FloatData = { values }
            }
        };
    }

    private static byte[] Ints(params int[] values) =>
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(1)]
    public void LiveOrInvalidArrayColumnsNeverAdoptGatherIndexRules(int column)
    {
        var schema = LibrarySchemas.Standard.EnumerateSignatures().Single(s => s.Name == "ArrayFeatureExtractor");
        var source = Estimators(schema).First().Model;
        source.Graph.Initializer.Single().Int64Data[0] = column;
        if (column == 1) source.Graph.Input.Add(Port("columns", 7, 3));
        var actual = PortableKernels.Lower(source, default);
        Assert.Equal("ArrayFeatureExtractor", Assert.Single(actual.Graph.Node).OpType);
    }

    [Theory]
    [InlineData("cycle")]
    [InlineData("duplicate")]
    [InlineData("missing")]
    [InlineData("child")]
    [InlineData("type")]
    public void InvalidTreesAreNeverFlattened(string fault)
    {
        var schema = LibrarySchemas.Standard.EnumerateSignatures()
            .Single(s => s.Name == "TreeEnsembleRegressor" && s.Since == 3);
        var source = Trees(schema).Model;
        var a = source.Graph.Node[0].Attribute.ToDictionary(item => item.Name);
        switch (fault)
        {
            case "cycle": a["nodes_truenodeids"].Ints[0] = 0; break;
            case "duplicate": a["target_nodeids"].Ints[1] = 1; break;
            case "missing": a["nodes_missing_value_tracks_true"].Ints[0] = 2; break;
            case "child": a["nodes_falsenodeids"].Ints[0] = long.MaxValue; break;
            case "type": a["nodes_values_as_tensor"].T.DataType = 11; break;
        }
        var actual = PortableKernels.Lower(source, default);
        Assert.Equal("TreeEnsembleRegressor", Assert.Single(actual.Graph.Node).OpType);
    }
}
