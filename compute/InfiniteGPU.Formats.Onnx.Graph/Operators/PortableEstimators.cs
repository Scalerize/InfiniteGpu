using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using InfiniteGPU.Compute.Operators;
using global::Onnx;
using static InfiniteGPU.Formats.Onnx.OnnxExpression;
using Field = global::Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Translate numeric feature transforms to the same checked operations as a dense model.
/// Keep other shapes, encodings and post-transforms on their original kernel.</summary>
internal sealed partial class PortableEstimators(NodeProto node, KernelTypes types, OnnxExpression graph,
    GraphNames names, List<TensorProto> parameters, long opset)
{
    internal static bool Supports(NodeProto candidate) =>
        candidate.Domain == OnnxOperations.EstimatorDomain ||
        candidate.Domain is "" or "ai.onnx" && candidate.OpType == "TfIdfVectorizer";

    internal static bool Expand(NodeProto node, ILibrarySchemas schemas, IReadOnlyDictionary<string, long> versions,
        KernelTypes types, GraphNames names, List<NodeProto> nodes, List<TensorProto> parameters, CancellationToken token)
    {
        string domain = versions.ContainsKey("") ? "" : "ai.onnx";
        long opset = versions.GetValueOrDefault(domain);
        if (opset is < 12 or > 26 ||
            !versions.TryGetValue(node.Domain, out long version) ||
            node.Domain == OnnxOperations.EstimatorDomain && version is < 1 or > 5 ||
            schemas.Onnx(OperatorKey.Onnx(node.Domain, node.OpType, version)) is not { } schema ||
            !OnnxOperations.IsComposition(schema) && !OnnxOperations.HasHistoricalConversion(schema)) return false;

        schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
        if (node.Attribute.Any(a => !schema.Attributes.Any(rule => rule.Name == a.Name)))
            throw new System.IO.InvalidDataException("Unknown estimator attribute.");
        if (node.Input.Count is < 1 or > 128 || node.Input.Any(string.IsNullOrEmpty) ||
            node.Output.Count != (node.OpType is "LinearClassifier" or "SVMClassifier" or "TreeEnsembleClassifier"
                ? 2 : 1) || node.Output.Any(string.IsNullOrEmpty) ||
            node.Output.Distinct(StringComparer.Ordinal).Count() != node.Output.Count ||
            node.Output.Any(node.Input.Contains) || node.Attribute.Any(a => a.RefAttrName.Length != 0 ||
                a.Type == Field.Floats && a.Floats.Count > TensorLiteral.MaximumElements ||
                a.Type == Field.Ints && a.Ints.Count > TensorLiteral.MaximumElements)) return false;

        // Validate the entire source before appending any helper nodes to the caller's scope.
        var body = new List<NodeProto>();
        var expression = new OnnxExpression(domain, names, body);
        var local = new List<TensorProto>();
        var adapter = new PortableEstimators(node, types, expression, names, local, opset);
        if (!adapter.Translate(token)) return false;
        if (body.Count > OnnxEnvelope.MaxNodes - nodes.Count) throw OnnxFields.Malformed();
        nodes.AddRange(body);
        parameters.AddRange(local);
        return true;
    }

    private string X => node.Input[0];
    private string Y => node.Output[0];
    private AttributeProto? Get(string name) => node.Attribute.FirstOrDefault(a => a.Name == name);

    private bool Translate(CancellationToken token)
    {
        var shape = types.FixedDimensions(X);
        if (node.OpType == "TfIdfVectorizer") return Frequencies(shape, token);
        if (shape is not [> 0, > 0]) return false;
        if (node.OpType == "ArrayFeatureExtractor") return ExtractFeatures(shape[1]);
        if (node.OpType != "FeatureVectorizer" && node.Input.Count != 1) return false;
        if (node.OpType == "OneHotEncoder") return OneHot();
        if (types.Resolve(X) != (int)ScalarType.Float32) return false;
        return node.OpType switch
        {
            "Binarizer" => Binarize(),
            "Imputer" => Impute(shape[1]),
            "Normalizer" => Normalize(),
            "Scaler" => Scale(shape[1]),
            "FeatureVectorizer" => Join(shape[0]),
            "LinearRegressor" or "LinearClassifier" => Linear(shape[1]),
            "SVMClassifier" or "SVMRegressor" => SupportVectors(shape[0], shape[1]),
            "TreeEnsemble" or "TreeEnsembleClassifier" or "TreeEnsembleRegressor" =>
                Forest(shape[1], token),
            "LabelEncoder" => Labels(token),
            _ => false
        };
    }

    private string Scalar(float value) =>
        graph.Constant(new TensorProto { DataType = 1, FloatData = { value } });

    private string Weights(AttributeProto values, params long[] dimensions) =>
        graph.Constant(new TensorProto { DataType = 1, Dims = { dimensions }, FloatData = { values.Floats } });

    private static bool Vector(AttributeProto? values, long width) =>
        values is { Type: Field.Floats, Floats.Count: > 0 } &&
        (values.Floats.Count == 1 || values.Floats.Count == width) && values.Floats.All(float.IsFinite);

    private bool Binarize()
    {
        var threshold = Get("threshold");
        if (threshold != null && (threshold is not { Type: Field.Float, HasF: true } ||
            !float.IsFinite(threshold.F))) return false;
        graph.Assign(Y, "Cast", [graph.Call("Greater", [X, Scalar(threshold?.F ?? 0)])], Integer("to", 1));
        return true;
    }

    private bool Impute(long width)
    {
        var fill = Get("imputed_value_floats");
        var missing = Get("replaced_value_float");
        if (fill == null || !Vector(fill, width) || Get("imputed_value_int64s") != null ||
            Get("replaced_value_int64") != null ||
            missing != null && missing is not { Type: Field.Float, HasF: true }) return false;
        float value = missing?.F ?? 0;
        string mask = float.IsNaN(value) ? graph.Call("IsNaN", [X]) : graph.Call("Equal", [X, Scalar(value)]);
        graph.Assign(Y, "Where", [mask, Weights(fill, fill.Floats.Count), X]);
        return true;
    }

    private bool Scale(long width)
    {
        var offset = Get("offset");
        var scale = Get("scale");
        if (offset == null || scale == null || !Vector(scale, width) ||
            scale.Floats.Count != offset.Floats.Count || !Vector(offset, width)) return false;
        int n = scale.Floats.Count;
        graph.Assign(Y, "Mul", [graph.Call("Sub", [X, Weights(offset, n)]), Weights(scale, n)]);
        return true;
    }

    // Only static axes produced here can be folded by the adapter. Never trust a live input as an axis.
    private void Axis(string output, string op, string value, long axis, int since)
    {
        if (opset < since)
        {
            graph.Assign(output, op, [value], new AttributeProto { Name = "axes", Type = Field.Ints, Ints = { axis } });
            return;
        }
        var name = names.Fresh("axis");
        parameters.Add(new TensorProto { Name = name, DataType = 7, Dims = { 1 }, Int64Data = { axis } });
        graph.Assign(output, op, [value, name]);
    }

    private bool Normalize()
    {
        var mode = Get("norm");
        if (mode != null && mode is not { Type: Field.String, HasS: true, S.Length: <= 3 }) return false;
        string norm = mode?.S.ToStringUtf8() ?? "MAX";
        if (norm is "L1" or "L2")
        {
            graph.Assign(Y, "LpNormalization", [X], Integer("axis", 1), Integer("p", norm == "L1" ? 1 : 2));
            return true;
        }
        if (norm != "MAX") return false;
        string maximum = names.Fresh("maximum");
        string lower = Scalar(float.MinValue);
        string comparable = graph.Call("Where", [graph.Call("Greater", [X, lower]), X, lower]);
        Axis(maximum, "ReduceMax", comparable, 1, 18);
        string divisor = graph.Call("Where", [graph.Call("Equal", [maximum, Scalar(0)]), Scalar(1), maximum]);
        graph.Assign(Y, "Div", [X, divisor]);
        return true;
    }
}
