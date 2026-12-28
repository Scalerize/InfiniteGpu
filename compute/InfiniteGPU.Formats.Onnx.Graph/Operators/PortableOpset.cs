using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using InfiniteGPU.Compute.Operators;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Apply a verified ONNX version conversion to a new header only.
/// The 22 to 21 TypeRestriction adapters are defined by onnx/onnx v1.21.0,
/// onnx/version_converter/convert.h. Never assume that closer versions are equivalent.</summary>
internal static class PortableOpset
{
    internal static bool Candidate(string name) => name is "RandomNormal" or "RandomUniform"
        or "RandomNormalLike" or "RandomUniformLike" or "Multinomial" or "RoiAlign" or "MaxRoiPool";

    internal static ModelProto Bind(ModelProto model, ILibrarySchemas schemas, KernelPrecision precision,
        CancellationToken token)
    {
        if (model.Functions.Count != 0 || model.TrainingInfo.Count != 0 ||
            model.OpsetImport is not [{ Domain: "" or "ai.onnx", Version: >= 22 and <= 25 } import] ||
            !model.Graph.Node.Any(op => Candidate(op.OpType))) return model;

        // A model-wide import applies to every node. The same proof must hold for all of them.
        var types = new KernelTypes(model.Graph, null);
        bool needed = false;
        foreach (var node in model.Graph.Node)
        {
            token.ThrowIfCancellationRequested();
            if (node.Domain != import.Domain || node.Attribute.Any(a => a.G != null || a.Graphs.Count != 0))
                return model;
            var key = OperatorKey.Onnx(node.Domain, node.OpType, import.Version);
            if (schemas.Onnx(key) is not { Since: > 0 and <= 22, Deprecated: false } schema || schema.WritesState)
                return model;
            types.Bind(node, schema, precision);
            if (schema.Since < 22) continue;

            if (!RestrictsBfloat16(schema.Name) ||
                schemas.Onnx(key with { Version = 21 }) is not { Deprecated: false } target ||
                !schema.Inputs.SequenceEqual(target.Inputs) || !schema.Outputs.SequenceEqual(target.Outputs) ||
                !schema.Attributes.SequenceEqual(target.Attributes)) return model;
            schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
            if (node.Attribute.Any(a => !schema.Attributes.Any(attribute => attribute.Name == a.Name)))
                return model;
            if (!Check(node.Input, schema.Inputs, schema, target) ||
                !Check(node.Output, schema.Outputs, schema, target)) return model;
        }

        if (!needed) return model;
        var converted = OnnxGraph.CreateHeader(model);
        converted.OpsetImport[0] = import.Clone();
        converted.OpsetImport[0].Version = 21;
        converted.Graph = model.Graph;
        return converted;

        bool Check(IReadOnlyList<string> values, SchemaPort[] ports, LibrarySchema from, LibrarySchema to)
        {
            for (int i = 0; i < values.Count; i++)
            {
                if (values[i].Length == 0) continue;
                if (KernelTypes.Variable(ports, i) is not { } slot) return false;
                int type = types.Resolve(values[i]);
                if (type is <= 0 or 16) return false;
                string element = (ScalarType)type switch
                {
                    ScalarType.Float32 => "float",
                    ScalarType.Float64 => "double",
                    _ => ((ScalarType)type).ToString().ToLowerInvariant()
                };
                string tensor = $"tensor({element})";
                if (!Allows(from) || !Allows(to)) return false;
                if (Candidate(from.Name) && !precision.HasCpu(from, slot, (ScalarType)type) &&
                    precision.HasCpu(to, slot, (ScalarType)type)) needed = true;

                bool Allows(LibrarySchema s) =>
                    s.Types.TryGetValue(slot, out var allowed) ? allowed.Contains(tensor) : slot == tensor;
            }
            return true;
        }
    }

    private static bool RestrictsBfloat16(string name) => name is
        "EyeLike" or "AveragePool" or "MaxPool" or "RandomUniform" or "RandomNormal" or "RandomNormalLike" or
        "RandomUniformLike" or "Multinomial" or "Bernoulli" or "ThresholdedRelu" or "Selu" or "Elu" or "Mish" or
        "HardSigmoid" or "HardSwish" or "Softsign" or "Softplus" or "Sin" or "Cos" or "Tan" or "Asin" or "Acos" or
        "Atan" or "Sinh" or "Cosh" or "Asinh" or "Acosh" or "Atanh" or "Round" or "Det" or
        "NegativeLogLikelihoodLoss" or "MaxUnpool" or "LpPool" or "MaxRoiPool" or "Conv" or "ConvTranspose" or
        "DeformConv" or "GlobalAveragePool" or "GlobalLpPool" or "InstanceNormalization" or "LpNormalization" or
        "Dropout" or "RoiAlign" or "RNN" or "GRU" or "LSTM" or "GridSample";
}
