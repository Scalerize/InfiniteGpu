using System.Text.Json;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

/// <summary>Optional local ONNX backend test data from the pinned onnx wheel.
/// No network, external initializers, model-specific rules or opset rewrites.
/// Keep reference-runtime limitations distinct from planner and worker refusals.</summary>
public sealed partial class OnnxCorpusTests(ITestOutputHelper log)
{
    private const string Variable = "INFINITEGPU_ONNX_CORPUS";
    private const int MaxTensorBytes = 32 << 20;
    private const long Budget = 256L << 20;

    // Both corpora share one native library resolver. Run each ABI in its own test host.
    private static readonly Lazy<string?> Provider = new(() =>
    {
        var provider = Environment.GetEnvironmentVariable("INFINITEGPU_ONNX_PROVIDER");
        if (string.IsNullOrEmpty(provider)) return null;
#if TEST_DIRECTML
        Assert.Contains(provider, new[] { "desktop", "extended-cpu" });
        InfiniteGPU.Desktop.Services.Isolation.RuntimeBinding.Initialize(provider == "extended-cpu");
        return provider;
#else
        throw new InvalidOperationException("Provider-specific conformance requires EnableDirectML.");
#endif
    });

    private sealed class CorpusFactAttribute : FactAttribute
    {
        public CorpusFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Variable)))
                Skip = "Set " + Variable + " to onnx/backend/test/data/node in the local wheel.";
        }
    }

    private sealed record Observation(string Case, string Operator, string Phase, string? Detail = null,
        double? Absolute = null, double? Relative = null, long Peak = 0, bool Rewritten = false,
        string? EngineFailure = null);

    [CorpusFact]
    public void CompareBundledOperatorsWithTheirPublicExamples()
    {
        string root = Environment.GetEnvironmentVariable(Variable)!;
        string? path = Environment.GetEnvironmentVariable("INFINITEGPU_ONNX_REPORT");
        using var report = string.IsNullOrWhiteSpace(path) ? null :
            new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        string? filter = Environment.GetEnvironmentVariable("INFINITEGPU_ONNX_CASE");
        var provider = Provider.Value;
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var failures = new List<string>();
        foreach (var directory in Directory.EnumerateDirectories(root, "test_*").Order(StringComparer.Ordinal))
        {
            if (!string.IsNullOrEmpty(filter) && !Path.GetFileName(directory).Contains(filter, StringComparison.Ordinal))
                continue;
            if (!string.IsNullOrEmpty(provider))
            {
                var proto = ModelProto.Parser.ParseFrom(Read(Path.Combine(directory, "model.onnx")));
                if ((GraphRequirements.Inspect(proto)?.CpuOnly == true) != (provider == "extended-cpu")) continue;
            }
            foreach (string data in Directory.EnumerateDirectories(directory, "test_data_set_*").Order(StringComparer.Ordinal))
            {
                var result = Inspect(directory, data);
                report?.WriteLine(JsonSerializer.Serialize(result, JsonSerializerOptions.Web));
                counts[result.Phase] = counts.GetValueOrDefault(result.Phase) + 1;
                // Every comparable dense case supported by the reference must also
                // compile and satisfy admission before and after the worker runs it.
                if (result.Phase is not ("pass" or "shape" or "reference" or "signature" or "external"))
                    failures.Add($"{result.Case} {result.Phase} {result.Detail}");
            }
        }
        foreach (var (phase, count) in counts) log.WriteLine($"{phase} {count}");
        Assert.NotEmpty(counts);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures.Take(10)));
    }

    private static Observation Inspect(string directory, string data)
    {
        string name = Path.GetFileName(directory) + "/" + Path.GetFileName(data);
        string operation = "";
        string phase = "format";
        try
        {
            byte[] model = Read(Path.Combine(directory, "model.onnx"));
            var graph = ModelProto.Parser.ParseFrom(model).Graph;
            operation = string.Join("+", graph.Node.Select(n => n.OpType).Distinct(StringComparer.Ordinal));
            var feeds = graph.Input.Where(port => !graph.Initializer.Any(t => t.Name == port.Name)).ToArray();
            if (feeds.Length == 0 || graph.Output.Count == 0)
                return new(name, operation, "signature", "Missing dense input or output.");
            if (feeds.Concat(graph.Output).FirstOrDefault(port => !Numeric(port)) is { } unsupported)
                return new(name, operation, "signature", unsupported.Type?.TensorType is { } tensor
                    ? $"Tensor element type {tensor.ElemType}." : $"Port kind {unsupported.Type?.ValueCase}.");
            if (graph.Initializer.Any(t => t.DataLocation != TensorProto.Types.DataLocation.Default || t.ExternalData.Count > 0))
                return new(name, operation, "external");
            var inputs = feeds.Select((port, i) => Value(port, data, "input", i)).ToArray();
            var expected = graph.Output.Select((port, i) => Value(port, data, "output", i)).ToArray();
            bool stochastic = graph.Node.Any(n => IsRandom(n, inputs));
            phase = "compile";
            byte[] executable = model;
            ExecutionAdmission? admission = null;
            string? rejection = null;
            long peak = 0;
            try
            {
                var stages = Compiler.Compile(model, inputs, Budget, 1);
                var stage = Assert.Single(stages);
                phase = "admission";
                admission = new ExecutionAdmission(stage.ModelBytes, Budget, MaxTensorBytes, default);
                peak = admission.Verify(inputs, default);
                executable = admission.Executable;
            }
            catch (Exception error) when (Refusal(error))
            {
                rejection = Detail(error);
            }

            // Only these trusted, local ONNX test files are run as references after a refusal.
            // Production still requires both resource checks above on every invocation.
            bool changed = !model.AsSpan().SequenceEqual(executable);
            if (rejection != null)
            {
                var reference = Execute(model, inputs, expected, stochastic);
                return reference.Error == null
                    ? new(name, operation, phase, rejection)
                    : new(name, operation, "reference", reference.Error, EngineFailure: phase + ": " + rejection);
            }

            phase = "runtime";
            var result = Execute(executable, inputs, expected, stochastic, admission);
            if (result.Error != null)
            {
                if (!changed && !result.ConstraintFailed) return new(name, operation, "reference", result.Error);
                var reference = Execute(model, inputs, expected, stochastic);
                return reference.Error == null
                    ? new(name, operation, "mismatch", result.Error, Rewritten: changed)
                    : new(name, operation, "reference", reference.Error, Rewritten: changed, EngineFailure: result.Error);
            }
            return new(name, operation, stochastic ? "shape" : "pass", null,
                result.Absolute, result.Relative, peak, changed);
        }
        catch (Exception error) when (Refusal(error) || error is IOException or Google.Protobuf.InvalidProtocolBufferException)
        {
            return new(name, operation, phase, Detail(error));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return new(name, operation, "unexpected", Detail(error));
        }
    }

    private static bool IsRandom(NodeProto node, NamedOnnxValue[] data)
    {
        if (node.OpType != "Dropout")
            return node.OpType.StartsWith("Random", StringComparison.Ordinal) || node.OpType is "Multinomial" or "Bernoulli";
        // Inference dropout is identity, as is training with zero probability.
        if (node.Input.Count < 3 || node.Input[2].Length == 0) return false;
        var mode = data.FirstOrDefault(x => x.Name == node.Input[2])?.AsTensor<bool>();
        if (mode is { Length: 1 } && !mode.GetValue(0)) return false;
        var ratio = data.FirstOrDefault(x => x.Name == node.Input[1])?.AsTensor<float>();
        return ratio is not { Length: 1 } || ratio.GetValue(0) != 0;
    }

    private static bool Numeric(ValueInfoProto value) =>
        value.Type?.TensorType?.ElemType is >= 1 and <= 7 or >= 9 and <= 13 or 16;

    private static bool Refusal(Exception error) => error is InvalidDataException or NotSupportedException or
        ArgumentException or InvalidOperationException or OverflowException or InsufficientMemoryException;

    private static string Detail(Exception error)
    {
        string message = error.GetType().Name + " " + error.Message.Replace('\r', ' ').Replace('\n', ' ');
        return message[..Math.Min(message.Length, 400)];
    }

    private static byte[] Read(string path)
    {
        if (new FileInfo(path).Length is <= 0 or > MaxTensorBytes) throw new InvalidDataException("Test file size.");
        return File.ReadAllBytes(path);
    }

    private static NamedOnnxValue Value(ValueInfoProto port, string data, string family, int position)
    {
        var tensor = TensorProto.Parser.ParseFrom(Read(Path.Combine(data, $"{family}_{position}.pb")));
        var shape = OnnxWeights.Inline(tensor);
        if (shape.ElementType != port.Type.TensorType.ElemType || shape.ByteCount > MaxTensorBytes)
            throw new NotSupportedException("The fixture does not contain a bounded tensor matching the port.");
        byte[]? converted = null;
        if (tensor.RawData.Length == 0 && shape.ByteCount > 0)
        {
            converted = new byte[shape.ByteCount];
            DenseTensorData.CopyTyped(tensor, 0, converted, default);
        }
        return TensorCodec.FromRaw(port.Name, shape.ElementType, shape.Dimensions.Select(n => checked((int)n)).ToArray(),
            converted == null ? tensor.RawData.Span : converted.AsSpan());
    }
}
