using System;
using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class ShapeInference
{
    // Only numeric tensor contracts. Map outputs (including ZipMap) and string labels
    // require a different wire representation and cannot be substituted with numbers.
    private static IEnumerable<(OperatorKey, ShapeBinding)> EstimatorRules()
    {
        const string ml = "ai.onnx.ml";
        foreach (var name in new[] { "Binarizer", "Imputer" })
            yield return (new(ml, name, 1), new(SameLayout));
        foreach (var name in new[] { "Normalizer", "Scaler", "LabelEncoder", "OneHotEncoder",
                     "ArrayFeatureExtractor", "FeatureVectorizer" })
            yield return (new(ml, name, name == "LabelEncoder" ? 2 : 1), new(Features));
        foreach (var name in new[] { "LinearRegressor", "SVMRegressor", "TreeEnsembleRegressor", "TreeEnsemble" })
            yield return (new(ml, name, name == "TreeEnsemble" ? 5 : 1), new(Regression, EstimatorCost));
        foreach (var name in new[] { "LinearClassifier", "SVMClassifier", "TreeEnsembleClassifier" })
            yield return (new(ml, name, 1), new(Classification, EstimatorCost));
    }

    private static long Examples(TensorLayout input) => input.Dimensions switch
    {
        [_] => 1,
        [long rows, _] => rows,
        _ => throw Invalid()
    };

    private static TensorLayout Features(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        var shape = input.Dimensions;
        switch (call.Key.Name)
        {
            case "ArrayFeatureExtractor":
                long count = TensorLayout.Elements(call.Input(1).Dimensions);
                if (shape.Length == 0 || count == 0 || call.Input(1).ElementType != 7) throw Invalid();
                return new(input.ElementType, shape.Length == 1 ? [1, count] : [.. shape.AsSpan(0, shape.Length - 1), count]);
            case "FeatureVectorizer":
                var widths = Attribute(call.Node, "inputdimensions")?.Ints;
                if (widths == null || widths.Count != call.Inputs.Length) throw Invalid();
                long n = Examples(input), width = 0;
                for (int i = 0; i < widths.Count; i++)
                {
                    if (widths[i] < 0 || Examples(call.Input(i)) != n) throw Invalid();
                    width = checked(width + widths[i]);
                }
                return new(1, [n, width]);
            case "OneHotEncoder":
                int categories = Attribute(call.Node, "cats_int64s")?.Ints.Count ?? 0;
                if (categories < 1 || Attribute(call.Node, "cats_strings") != null) throw Invalid();
                return new(1, [.. shape, categories]);
            case "LabelEncoder":
                var keys = LabelTable(call.Node, "keys");
                var values = LabelTable(call.Node, "values");
                if (keys.Count != values.Count || keys.Type != input.ElementType) throw Invalid();
                return new(values.Type, shape);
            default: return new(1, shape);
        }
    }

    private static (int Type, long Count) LabelTable(NodeProto node, string prefix)
    {
        if (Attribute(node, prefix + "_strings") != null) throw Invalid();
        var values = Attribute(node, prefix + "_tensor")?.T;
        var ints = Attribute(node, prefix + "_int64s")?.Ints;
        var floats = Attribute(node, prefix + "_floats")?.Floats;
        return (values, ints, floats) switch
        {
            ({ Dims: [> 0], DataType: 1 or 5 or 6 or 7 or 11 }, null, null) => (values.DataType, values.Dims[0]),
            (null, { Count: > 0 }, null) => (7, ints.Count),
            (null, null, { Count: > 0 }) => (1, floats.Count),
            _ => throw Invalid()
        };
    }

    private static TensorLayout Regression(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        long count = call.Key.Name switch
        {
            "LinearRegressor" => Int(call.Node, "targets", 1),
            "SVMRegressor" => 1,
            _ => Int(call.Node, "n_targets", 1)
        };
        if (count < 1) throw Invalid();
        return new(call.Key.Name == "TreeEnsemble" ? input.ElementType : 1, [Examples(input), count]);
    }

    private static int ClassCount(NodeProto node)
    {
        string key = node.OpType == "TreeEnsembleClassifier" ? "classlabels_int64s" : "classlabels_ints";
        int labels = Attribute(node, key)?.Ints.Count ?? 0;
        if (labels == 0 || Attribute(node, "classlabels_strings") != null) throw Invalid();
        return labels;
    }

    private static TensorLayout Classification(in ShapeCall call, int index, TensorLayout? declaration)
    {
        long rows = Examples(call.Input(0));
        long classes = ClassCount(call.Node);
        if (index == 0) return new(7, [rows]);
        long scores = classes;
        if (call.Key.Name == "SVMClassifier" && Attribute(call.Node, "prob_a")?.Floats.Count is not > 0 &&
            Attribute(call.Node, "vectors_per_class")?.Ints.Any(v => v > 0) == true)
            scores = classes <= 2 ? 2 : checked(classes * (classes - 1) / 2);
        if (call.Key.Name == "LinearClassifier")
        {
            int offsets = Attribute(call.Node, "intercepts")?.Floats.Count ?? 0;
            if (offsets != classes && !(classes == 2 && offsets == 1)) throw Invalid();
            if (Attribute(call.Node, "coefficients")?.Floats.Count != checked(offsets * call.Input(0).Dimensions[^1]))
                throw Invalid();
        }
        return new(1, [rows, scores]);
    }

    private static OperatorCost EstimatorCost(ShapeCall call)
    {
        var x = call.Input(0);
        long rows = Examples(x);
        long features = x.Dimensions[^1];
        // Non-linear SVM uses a dense support kernel, pairwise scores, votes and, when
        // calibrated, a probability matrix per example. These arrays survive until reduction.
        long workspace = checked(rows * features * sizeof(float));
        double work = (double)features * rows;
        if (call.Key.Name is "SVMClassifier" or "SVMRegressor")
        {
            long width = call.Key.Name == "SVMClassifier" ? ClassCount(call.Node) : 1;
            long vectors = Attribute(call.Node, "vectors_per_class")?.Ints.Sum() ?? Int(call.Node, "n_supports", 0);
            if (vectors < 0) throw Invalid();
            workspace = checked(workspace + rows * (vectors * 4 + width * 8 + width * width * 8));
            work *= Math.Max(width, vectors);
        }
        return new(workspace, work);
    }
}
