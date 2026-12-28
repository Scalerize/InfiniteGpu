using System;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using global::Onnx;
using static InfiniteGPU.Formats.Onnx.OnnxExpression;
using Field = global::Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal sealed partial class PortableEstimators
{
    private bool ExtractFeatures(long features)
    {
        if (node.Input.Count != 2 || node.Attribute.Count != 0 ||
            (ScalarType)types.Resolve(X) is not (ScalarType.Float32 or ScalarType.Int64 or ScalarType.Int32))
            return false;

        // ArrayFeatureExtractor rejects negative positions. Gather wraps them around,
        // so an unverified, live or overridable index vector cannot be substituted.
        string index = node.Input[1];
        if (types.FixedParameter(index) is not { DataType: 7, Dims: [> 0], ExternalData.Count: 0,
            DataLocation: TensorProto.Types.DataLocation.Default, Segment: null } columns ||
            DenseTensorData.Inline(columns).Integers is not { Length: > 0 } positions ||
            positions.Any(n => n < 0 || n >= features)) return false;
        graph.Assign(Y, "Gather", [X, index], Integer("axis", 1));
        return true;
    }

    private bool RawScores() => Get("post_transform") is null ||
        Get("post_transform") is { Type: Field.String, HasS: true, S.Length: 4 } transform &&
            transform.S.ToStringUtf8() == "NONE";

    private AttributeProto? Labels(string name)
    {
        if (Get(name) is not { Type: Field.Ints, Ints.Count: >= 3 } labels ||
            Get("classlabels_strings") != null || labels.Ints.Distinct().Count() != labels.Ints.Count)
            return null;
        return labels;
    }

    private void Predict(string scores, AttributeProto labels)
    {
        bool identity = true;
        for (int i = 0; i < labels.Ints.Count; ++i) identity &= labels.Ints[i] == i;
        string positions = identity ? Y : names.Fresh("positions");
        graph.Assign(positions, "ArgMax", [scores], Integer("axis", 1), Integer("keepdims", 0));
        if (!identity) graph.Assign(Y, "Gather", [graph.Vector(labels.Ints.ToArray()), positions], Integer("axis", 0));
    }

    private bool SupportVectors(long rows, long features)
    {
        if (!RawScores() ||
            Get("kernel_params") is not { Type: Field.Floats, Floats.Count: 3 } settings ||
            Get("coefficients") is not { Type: Field.Floats, Floats.Count: > 0 } weights ||
            Get("rho") is not { Type: Field.Floats, Floats.Count: 1 } rho ||
            !settings.Floats.All(float.IsFinite) || !weights.Floats.All(float.IsFinite) || !float.IsFinite(rho.Floats[0]) ||
            Get("kernel_type") is not (null or { Type: Field.String, HasS: true, S.Length: <= 7 })) return false;

        string kernel = Get("kernel_type")?.S.ToStringUtf8() ?? "LINEAR";
        if (node.OpType == "SVMClassifier")
        {
            // The multi-class linear encoding has one independent score per class.
            // Pairwise SVC voting and probability calibration use different layouts.
            if (Labels("classlabels_ints") is not { } labels || kernel != "LINEAR" ||
                Get("vectors_per_class") != null || Get("support_vectors") != null ||
                Get("prob_a") != null || Get("prob_b") != null ||
                !MatrixShape(weights, labels.Ints.Count, features)) return false;
            string scores = node.Output[1];
            graph.Assign(scores, "Gemm", [X, Weights(weights, labels.Ints.Count, features), Scalar(rho.Floats[0])],
                Integer("transB", 1));
            Predict(scores, labels);
            return true;
        }

        if (Get("n_supports") is not { Type: Field.Int, HasI: true, I: >= 0 } supports ||
            Get("one_class") is not (null or { Type: Field.Int, HasI: true, I: 0 or 1 })) return false;
        long count = supports.I;
        bool classify = Get("one_class")?.I == 1;
        string output = classify ? names.Fresh("decision") : Y;
        string operand = X;
        if (count == 0)
        {
            if (kernel != "LINEAR" || Get("support_vectors") != null || weights.Floats.Count != features) return false;
        }
        else
        {
            if (weights.Floats.Count != count || Get("support_vectors") is not { Type: Field.Floats } vectors ||
                !MatrixShape(vectors, count, features) || !vectors.Floats.All(float.IsFinite)) return false;
            var parameters = settings.Floats;
            if (kernel is not ("LINEAR" or "RBF" or "POLY" or "SIGMOID") ||
                kernel == "POLY" && (parameters[2] is < 1 or > 16 || parameters[2] != MathF.Truncate(parameters[2])) ||
                kernel == "RBF" && rows > (1L << 22) / vectors.Floats.Count) return false;
            operand = Project(kernel, Weights(vectors, count, features), parameters[0], parameters[1], parameters[2]);
        }

        graph.Assign(output, "Gemm", [operand, Weights(weights, 1, weights.Floats.Count), Scalar(rho.Floats[0])],
            Integer("transB", 1));
        if (classify)
            graph.Assign(Y, "Where", [graph.Call("Greater", [output, Scalar(0)]), Scalar(1), Scalar(-1)]);
        return true;
    }

    private static bool MatrixShape(AttributeProto data, long rows, long columns) =>
        rows > 0 && columns > 0 && data.Floats.Count % rows == 0 && data.Floats.Count / rows == columns;

    private string Project(string kernel, string vectors, float gamma, float offset, float degree)
    {
        if (kernel == "RBF")
        {
            // Compute actual squared differences. The equivalent difference of
            // three dot products loses small distances between large vectors.
            string rows = names.Fresh("rows");
            Axis(rows, "Unsqueeze", X, 1, 13);
            string difference = graph.Call("Sub", [rows, vectors]);
            string squares = graph.Call("Mul", [difference, difference]);
            string norm = names.Fresh("norm");
            Axis(norm, "ReduceSum", squares, 2, 13);
            string scores = names.Fresh("scores");
            Axis(scores, "Squeeze", norm, 2, 13);
            return graph.Call("Exp", [graph.Call("Mul", [scores, Scalar(-gamma)])]);
        }

        string linear = graph.Call("Gemm", [X, vectors], Integer("transB", 1));
        if (kernel == "LINEAR") return linear;
        string shifted = graph.Call("Add", [graph.Call("Mul", [linear, Scalar(gamma)]), Scalar(offset)]);
        if (kernel == "SIGMOID") return graph.Call("Tanh", [shifted]);
        return degree switch
        {
            1 => shifted,
            2 => graph.Call("Mul", [shifted, shifted]),
            3 => graph.Call("Mul", [graph.Call("Mul", [shifted, shifted]), shifted]),
            _ => graph.Call("Pow", [shifted, Scalar(degree)])
        };
    }
}
