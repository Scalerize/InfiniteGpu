using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.PartitionTests;

public sealed partial class OnnxCorpusTests
{
    private sealed class Comparison
    {
        internal bool ConstraintFailed { get; set; }
        internal string? Error { get; set; }
        internal double Absolute { get; private set; }
        internal double Relative { get; private set; }

        internal void Compare(NamedOnnxValue reference, NamedOnnxValue result, bool shapeOnly)
        {
            switch (reference.Value)
            {
                case Tensor<float> t: Numeric(t, 1e-5, 1e-3, x => x); break;
                case Tensor<double> t: Numeric(t, 1e-8, 1e-5, x => x); break;
                case Tensor<Float16> t: Numeric(t, 5e-3, 2e-2, x => (float)x); break;
                case Tensor<BFloat16> t: Numeric(t, 2e-2, 3e-2, x => (float)x); break;
                case Tensor<bool> t: Exact(t); break;
                case Tensor<byte> t: Exact(t); break;
                case Tensor<sbyte> t: Exact(t); break;
                case Tensor<ushort> t: Exact(t); break;
                case Tensor<short> t: Exact(t); break;
                case Tensor<int> t: Exact(t); break;
                case Tensor<long> t: Exact(t); break;
                case Tensor<uint> t: Exact(t); break;
                case Tensor<ulong> t: Exact(t); break;
                default: throw new NotSupportedException("Non-numeric output.");
            }

            Tensor<T>? Values<T>(Tensor<T> expected)
            {
                if (result.Value is not Tensor<T> actual || !actual.Dimensions.SequenceEqual(expected.Dimensions))
                {
                    Error = "Output type or dimensions differ for " + reference.Name;
                    return null;
                }
                return shapeOnly ? null : actual;
            }

            void Exact<T>(Tensor<T> expected)
            {
                if (Values(expected) is { } actual && !actual.SequenceEqual(expected))
                    Error = "Integer or boolean result differs for " + reference.Name;
            }

            void Numeric<T>(Tensor<T> expected, double absolute, double relative, Func<T, double> number)
            {
                if (Values(expected) is not { } actual) return;
                for (int i = 0; i < expected.Length; ++i)
                {
                    double left = number(expected.GetValue(i)), right = number(actual.GetValue(i));
                    if (left.Equals(right)) continue; // Same infinities or matching NaNs.
                    double difference = Math.Abs(left - right);
                    if (!double.IsFinite(difference) || difference > absolute + relative * Math.Abs(left))
                    {
                        Error = FormattableString.Invariant($"Numeric result differs at {reference.Name}[{i}] ({left:G8}, {right:G8}).");
                        return;
                    }
                    Absolute = Math.Max(Absolute, difference);
                    Relative = Math.Max(Relative, difference / Math.Max(Math.Abs(left), 1e-12));
                }
            }
        }
    }

    private static Comparison Execute(byte[] model, NamedOnnxValue[] inputs, NamedOnnxValue[] expected, bool shapeOnly,
        ExecutionAdmission? admission = null)
    {
        var comparison = new Comparison();
        try
        {
            using var settings = new SessionOptions
            {
                IntraOpNumThreads = 1, InterOpNumThreads = 1,
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
            };
            using var session = new InferenceSession(model, settings);
            using var pins = new PinnedInferenceInputs(inputs);
            using var results = session.Run(pins.Names, pins.Values);
            if (admission != null)
            {
                comparison.ConstraintFailed = true;
                admission.VerifyOutputs(results.Select(value => InferenceTensors.Copy(value, MaxTensorBytes)).ToArray());
                comparison.ConstraintFailed = false;
            }
            if (results.Count != expected.Length) comparison.Error = "The number of outputs differs.";
            foreach (var port in expected)
            {
                if (comparison.Error != null) break;
                var result = results.FirstOrDefault(value => value.Name == port.Name);
                if (result == null) comparison.Error = "Missing output " + port.Name;
                else comparison.Compare(port, result, shapeOnly);
            }
            if (comparison.Error != null || !shapeOnly) return comparison;
            var nodes = Onnx.ModelProto.Parser.ParseFrom(model).Graph.Node;
            if (nodes.Any(n => n.OpType is "Bernoulli" or "RandomUniformLike") &&
                nodes.Any(n => n.OpType is "Bernoulli" or "Less" or "Greater"))
            {
                foreach (var output in results)
                {
                    bool binary = output.Value switch
                    {
                        Tensor<Float16> t => t.All(v => (float)v is 0 or 1),
                        Tensor<BFloat16> t => t.All(v => (float)v is 0 or 1),
                        Tensor<bool> => true,
                        System.Collections.IEnumerable t => t.Cast<object>().All(v => Convert.ToDouble(v) is 0 or 1),
                        _ => false
                    };
                    if (!binary) comparison.Error = "The Bernoulli output is not binary.";
                }
            }
            if (inputs.Length == 3 && inputs[0].Value is Tensor<float> x &&
                inputs[1].Value is Tensor<float> { Length: 1 } probability &&
                inputs[2].Value is Tensor<bool> { Length: 1 } && nodes is [{ OpType: "Dropout" }])
            {
                // A reference generated with NumPy and an ORT worker need not draw
                // the same mask. Check the equation against the worker's own mask.
                var output = results.First(r => r.Name == expected[0].Name).AsTensor<float>();
                var mask = expected.Length == 2 ? results.First(r => r.Name == expected[1].Name).AsTensor<bool>() : null;
                float scale = 1 / (1 - probability.GetValue(0));
                for (int i = 0; i < x.Length; ++i)
                {
                    float y = output.GetValue(i);
                    bool keep = mask?.GetValue(i) ?? y != 0;
                    if (y == (keep ? x.GetValue(i) * scale : 0)) continue;
                    comparison.Error = "The dropout mask disagrees with the scaled output.";
                    break;
                }
            }
        }
        catch (Exception error) when (error is OnnxRuntimeException || Refusal(error))
        {
            comparison.Error = Detail(error);
        }
        return comparison;
    }
}
