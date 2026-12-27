using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class OperatorShapeTests
{
    private static AttributeProto Values(string name, params float[] values) =>
        new() { Name = name, Floats = { values }, Type = AttributeProto.Types.AttributeType.Floats };

    private static NodeProto Estimator(string name, string[] inputs, params AttributeProto[] features)
    {
        var node = Op(name, inputs, "hidden");
        node.Domain = "ai.onnx.ml";
        node.Attribute.Add(features);
        return node;
    }

    private static TensorLayout Predict(NodeProto node, TensorLayout?[] inputs, int version = 21,
        int output = 0, TensorLayout? declaration = null)
    {
        var call = new ShapeCall(OperatorKey.Onnx(node.Domain, node.OpType, version), node, inputs);
        return OperatorShapes.Standard.Resolve(call.Key)(call, output, declaration);
    }

    [Fact]
    public void TabularClassifierProducesTwoIndependentNumericPortsAcrossTheBoundary()
    {
        var model = Model("two classes from real-valued features");
        model.OpsetImport.Add(new OperatorSetIdProto { Domain = "ai.onnx.ml", Version = 1 });
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, "rows", 2));
        var classify = Estimator("LinearClassifier", ["data"], Vector("classlabels_ints", 4, 7),
            Values("coefficients", 1, -1, -1, 1), Values("intercepts", 0, 0));
        classify.Output.Add("raw");
        graph.Node.Add(classify);
        graph.Node.Add(Op("Identity", ["hidden"], "labels"));
        graph.Node.Add(Op("Relu", ["raw"], "scores"));
        graph.Output.Add(Tensor("labels", 7, "rows"));
        graph.Output.Add(Tensor("scores", 1, "rows", 2));
        var profile = Assert.IsType<KernelProfileDto>(GraphRequirements.Inspect(model));
        Assert.Equal(KernelProfileDto.SpecializedShapes, profile.Operators);
        var source = model.ToByteArray();
        NamedOnnxValue[] data = [Input("data", new[] { 4f, 1, 1, 7, 2, 1 }, 3, 2)];
        var stages = Compiler.Compile(source, data, 1 << 20, 2);
        Assert.Equal(2, stages.Count);
        var result = Inference.Compare(source, stages, data);
        Assert.Equal([4L, 7, 4], result["labels"].AsTensor<long>().ToArray());
        Assert.Equal([3f, 0, 0, 6, 1, 0], result["scores"].AsTensor<float>().ToArray());
    }

    [Theory]
    [InlineData("Normalizer")]
    [InlineData("Scaler")]
    [InlineData("Binarizer")]
    [InlineData("Imputer")]
    [InlineData("LinearRegressor")]
    public void NumericEstimatorsHaveConcreteBoundariesWithoutValueInfo(string name)
    {
        var op = Estimator(name, ["data"]);
        switch (name)
        {
            case "Scaler": op.Attribute.Add([Values("scale", 2), Values("offset", 1)]); break;
            case "Imputer": op.Attribute.Add(Values("imputed_value_floats", -2)); break;
            case "LinearRegressor":
                op.Attribute.Add([Number("targets", 2), Values("coefficients", 1, 2, 3, 4, 5, 6),
                    Values("intercepts", 0, -2)]);
                break;
        }
        Compare(op, [Data("data", 4, 3)], [4, name == "LinearRegressor" ? 2 : 3]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NumericTreeWithoutInlineShapes(bool classifier)
    {
        var model = Model("tree");
        model.OpsetImport.Add(new OperatorSetIdProto { Domain = "ai.onnx.ml", Version = 3 });
        var node = Estimator("TreeEnsemble" + (classifier ? "Classifier" : "Regressor"), ["x"],
            Vector("nodes_treeids", 0, 0, 0), Vector("nodes_nodeids", 0, 1, 2),
            Vector("nodes_featureids", 0, 0, 0), Vector("nodes_truenodeids", 1, 0, 0),
            Vector("nodes_falsenodeids", 2, 0, 0), Values("nodes_values", 0, 0, 0),
            new AttributeProto { Name = "nodes_modes", Type = AttributeProto.Types.AttributeType.Strings,
                Strings = { ByteString.CopyFromUtf8("BRANCH_LEQ"), ByteString.CopyFromUtf8("LEAF"),
                    ByteString.CopyFromUtf8("LEAF") } });
        var prefix = classifier ? "class" : "target";
        node.Attribute.Add([Vector(prefix + "_treeids", 0, 0), Vector(prefix + "_nodeids", 1, 2),
            Vector(prefix + "_ids", 0, 0),
            Values(prefix + "_weights", classifier ? 0 : -2, classifier ? 1 : 3)]);
        if (classifier)
        {
            node.Attribute.Add(Vector("classlabels_int64s", 3, 6));
            node.Output.Add("confidence");
        }
        else node.Attribute.Add(Number("n_targets", 1));
        model.Graph.Input.Add(Tensor("x", 1, "n", 1));
        model.Graph.Node.Add(node);
        model.Graph.Node.Add(Op("Identity", ["hidden"], "prediction"));
        model.Graph.Output.Add(Tensor("prediction", classifier ? 7 : 1, classifier ? ["n"] : ["n", 1]));
        if (classifier)
        {
            model.Graph.Node.Add(Op("Identity", ["confidence"], "result"));
            model.Graph.Output.Add(Tensor("result", 1, "n", 2));
        }
        var source = model.ToByteArray();
        NamedOnnxValue[] data = [Input("x", new[] { -1f, 0, 1, 4 }, 4, 1)];
        var stages = Compiler.Compile(source, data, 1 << 20, 2);
        Assert.Equal(2, stages.Count);
        var result = Inference.Compare(source, stages, data);
        if (classifier) Assert.Equal([3L, 3, 6, 6], result["prediction"].AsTensor<long>().ToArray());
        else Assert.Equal([-2f, -2, 3, 3], result["prediction"].AsTensor<float>().ToArray());
    }

    [Fact]
    public void ExtractEncodeAndStackFeatureBlocks()
    {
        var index = Input("indices", new long[] { 2, 0 }, 2);
        Compare(Estimator("ArrayFeatureExtractor", ["a", "indices"]), [Data("a", 3), index], [1, 2]);
        Compare(Estimator("ArrayFeatureExtractor", ["a", "indices"]), [Data("a", 4, 3, 5), index], [4, 3, 2]);
        Compare(Estimator("OneHotEncoder", ["a"], Vector("cats_int64s", 2, 3, 4)),
            [Input("a", new long[] { 3, 4, 2, 3 }, 2, 2)], [2, 2, 3]);
        Compare(Estimator("FeatureVectorizer", ["a", "b"], Vector("inputdimensions", 1, 4)),
            [Data("a", 4, 2), Data("b", 4, 3)], [4, 5]);
    }

    [Theory]
    [InlineData(2, false, 2)]
    [InlineData(4, false, 6)]
    [InlineData(4, true, 4)]
    public void SvmScoreCountAccountsForPairwiseDecisionsAndCalibration(int classes, bool calibrated, int scores)
    {
        var node = Estimator("SVMClassifier", ["a"],
            Vector("classlabels_ints", Enumerable.Range(1, classes).Select(v => (long)v).ToArray()),
            Vector("vectors_per_class", Enumerable.Repeat(1L, classes).ToArray()));
        node.Output.Add("scores");
        if (calibrated) node.Attribute.Add(Values("prob_a", 1));
        TensorLayout?[] inputs = [new(1, [5, 3])];
        var layout = Predict(node, inputs, 1, 1);
        Assert.Equal([5L, scores], layout.Dimensions);
        var binding = OperatorShapes.Standard.Bind(new("ai.onnx.ml", node.OpType, 1));
        var cost = binding.Estimate!(new(new("ai.onnx.ml", node.OpType, 1), node, inputs));
        Assert.True(cost.WorkspaceBytes >= classes * classes * 4 * 5);
    }

    [Fact]
    public void NumericLabelsRequireAnExactTableAndUnsupportedStructuredResultsStayClosed()
    {
        var node = Estimator("LabelEncoder", ["x"], Vector("keys_int64s", 1, 2, 3), Values("values_floats", 1, 2, 3));
        TensorLayout?[] data = [new(7, [2, 3])];
        Assert.Equal(1, Predict(node, data, 2).ElementType);
        node.Attribute[1].Floats.RemoveAt(2);
        Assert.Throws<InvalidOperationException>(() => Predict(node, data, 2));
        node.Attribute[1] = Text("values_strings", "text");
        Assert.Throws<InvalidOperationException>(() => Predict(node, data, 2));
        foreach (var unsupported in new[] { "ZipMap", "DictVectorizer", "ExternalOp", "CategoryMapper" })
            Assert.Throws<NotSupportedException>(() => ExecutionAdmission.CheckOperator(Estimator(unsupported, ["x"])));
        node.Domain = "ai.onnx.ml.ext";
        Assert.Throws<NotSupportedException>(() => ExecutionAdmission.CheckOperator(node));
    }
}
