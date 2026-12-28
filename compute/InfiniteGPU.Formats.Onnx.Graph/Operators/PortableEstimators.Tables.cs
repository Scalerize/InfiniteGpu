using System;
using System.Linq;
using System.Threading;
using InfiniteGPU.Compute.Operators;
using global::Onnx;
using static InfiniteGPU.Formats.Onnx.OnnxExpression;
using Field = global::Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal sealed partial class PortableEstimators
{
    private bool Join(long rows)
    {
        if (Get("inputdimensions") is not { Type: Field.Ints } widths ||
            node.Input.Count < 2 || widths.Ints.Count != node.Input.Count) return false;
        for (int i = 0; i < widths.Ints.Count; ++i)
        {
            string port = node.Input[i];
            if (types.Resolve(port) != (int)ScalarType.Float32 ||
                types.FixedDimensions(port) is not [long n, long width] ||
                n != rows || width < 1 || width != widths.Ints[i]) return false;
        }
        graph.Assign(Y, "Concat", [.. node.Input], Integer("axis", 1));
        return true;
    }

    private bool OneHot()
    {
        if (types.Resolve(X) != (int)ScalarType.Int64 ||
            Get("cats_int64s") is not { Type: Field.Ints, Ints.Count: > 0 } cats ||
            Get("cats_strings") != null || Get("zeros") is not (null or { Type: Field.Int, HasI: true, I: 1 }) ||
            cats.Ints.Distinct().Count() != cats.Ints.Count) return false;
        string values = names.Fresh("labels");
        Axis(values, "Unsqueeze", X, 2, 13);
        var categories = graph.Constant(new TensorProto
        {
            DataType = 7, Dims = { cats.Ints.Count }, Int64Data = { cats.Ints }
        });
        graph.Assign(Y, "Cast", [graph.Call("Equal", [values, categories])], Integer("to", 1));
        return true;
    }

    private bool Linear(long features)
    {
        bool classifier = node.OpType == "LinearClassifier";
        if (!RawScores() ||
            Get("coefficients") is not { Type: Field.Floats, Floats.Count: > 0 } weights ||
            !weights.Floats.All(float.IsFinite)) return false;

        long count;
        if (classifier)
        {
            if (Labels("classlabels_ints") is not { } labels ||
                Get("multi_class") is not (null or { Type: Field.Int, HasI: true, I: 0 or 1 })) return false;
            count = labels.Ints.Count;
        }
        else
        {
            var targets = Get("targets");
            if (targets is not (null or { Type: Field.Int, HasI: true, I: > 0 })) return false;
            count = targets?.I ?? 1;
        }
        var bias = Get("intercepts");
        if (count > weights.Floats.Count || features != weights.Floats.Count / count ||
            weights.Floats.Count % count != 0 || bias != null &&
            (bias.Type != Field.Floats || bias.Floats.Count != count || !bias.Floats.All(float.IsFinite))) return false;
        string scores = classifier ? node.Output[1] : Y;
        string matrix = Weights(weights, count, features);
        graph.Assign(scores, "Gemm", bias == null ? [X, matrix] : [X, matrix, Weights(bias, count)],
            Integer("transB", 1));
        if (classifier) Predict(scores, Get("classlabels_ints")!);
        return true;
    }

    private bool Labels(CancellationToken token)
    {
        // This bounded representation materializes a predicate and a selection per table row.
        // Large tables retain the indexed native kernel.
        if (Get("keys_floats") is not { Type: Field.Floats, Floats.Count: > 0 and <= 32 } keys ||
            Get("values_floats") is not { Type: Field.Floats } values ||
            node.Attribute.Any(a => a.Name is not ("keys_floats" or "values_floats" or "default_float")) ||
            Get("default_float") is not (null or { Type: Field.Float, HasF: true }) ||
            keys.Floats.Count != values.Floats.Count || !keys.Floats.All(float.IsFinite) ||
            !values.Floats.All(float.IsFinite) || keys.Floats.Distinct().Count() != keys.Floats.Count) return false;

        float other = Get("default_float")?.F ?? -0f;
        if (!float.IsFinite(other)) return false;
        string result = Scalar(other);
        for (int i = 0; i < keys.Floats.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            string selected = graph.Call("Equal", [X, Scalar(keys.Floats[i])]);
            string next = i + 1 == keys.Floats.Count ? Y : names.Fresh("mapping");
            graph.Assign(next, "Where", [selected, Scalar(values.Floats[i]), result]);
            result = next;
        }
        return true;
    }
}
