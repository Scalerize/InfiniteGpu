using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.TestHost;

/// <summary>One opt-in ledger per successful group of synthetic signature tests.</summary>
public sealed partial class SignatureEvidence
{
    private readonly string? _directory;
    private readonly RegionRuntime _runtime;
    private readonly List<Row> _rows = [];
    private readonly Dictionary<LibrarySchema, string> _ids = new(ReferenceEqualityComparer.Instance);
    private string? _signature;
    private int _sample;
    private int _start;

    public SignatureEvidence() : this(Environment.GetEnvironmentVariable("INFINITEGPU_SIGNATURE_PROOFS"),
        Environment.GetEnvironmentVariable("INFINITEGPU_SIGNATURE_BATCH"),
        Environment.GetEnvironmentVariable("INFINITEGPU_SIGNATURE_RETRY")) { }

    internal SignatureEvidence(string? directory, string? batch, string? retry)
    {
        _directory = directory;
        _batch = batch;
        _selection = ReadSelection(retry);
        if (string.IsNullOrEmpty(_directory))
        {
            _runtime = new([OrtRegionBackend.Cpu(1)]);
            return;
        }
        _ids = Catalog.Value;
        var backends = RegionBackends.ForTests();
        if (Environment.GetEnvironmentVariable("INFINITEGPU_SIGNATURE_TIMINGS") == "1") _timings = [];
        _runtime = new([new PlacementWitness(backends[0], backends[1..], Collect,
            _timings == null ? null : value => _timings.Add(new(_rows[^1], value)))]);
    }

    /// <summary>Begin a synchronous test. The next case cannot inherit the previous case's evidence.</summary>
    public RegionRuntime For(LibrarySchema schema)
    {
        if (_ids.Count == 0) return _runtime;
        CheckPrevious();
        _signature = _ids[schema];
        _start = _rows.Count;
        _sample = 0;
        return _runtime;
    }

    private void CheckPrevious()
    {
        if (_signature != null && _rows.Count == _start)
            throw new InvalidDataException($"No CPU execution for {_signature}.");
    }

    private void Collect(TensorRegion graph, ExecutionTarget target, string status, string digest,
        ImmutableArray<ImmutableArray<long>> dimensions)
    {
        string signature = _signature ?? throw new InvalidDataException("Execution has no active signature.");
        if (target.Processor == Processor.Cpu) _sample++;
        string steps = string.Join(" > ", graph.Steps.Select(step => step.Operation.Kind));
        string inputs = string.Join(" ", graph.Values.Take(graph.InputCount).Select(Describe));
        string outputs = string.Join(" ", graph.Outputs.Select((id, i) => dimensions.IsEmpty
            ? Describe(graph.Values[id]) : $"{graph.Values[id].Type}[{string.Join(',', dimensions[i])}]"));
        _rows.Add(new(signature, _sample, graph.Phase.ToString(), inputs, steps, outputs,
            target.Processor.ToString(), target.Provider, target.Index, status, digest));

        static string Describe(TensorSpec value) => $"{value.Type}[{string.Join(',', value.Dimensions)}]";
    }

    public void Text(LibrarySchema schema, TextValue[] inputs, TextValue output)
    {
        if (_ids.Count == 0) return;
        var operation = AtenOperations.BindText(schema, inputs);
        Managed(schema, "ManagedText", operation.ToString(), string.Join(" ", inputs.Select(v => v.Kind)),
            output.Kind.ToString(), writer =>
            {
                writer.Write((byte)output.Kind);
                switch (output.Kind)
                {
                    case TextValueKind.String: writer.Write(output.Text); break;
                    case TextValueKind.Integer: writer.Write(output.Integer); break;
                    case TextValueKind.Boolean: writer.Write(output.Boolean); break;
                    case TextValueKind.Real: writer.Write(output.Real); break;
                    case TextValueKind.List:
                    case TextValueKind.Tuple:
                        writer.Write(output.Items.Length);
                        foreach (string item in output.Items) writer.Write(item);
                        break;
                    default: throw new InvalidDataException("A text operation returned no result.");
                }
            });
    }

    public void Scalar(LibrarySchema schema, ScalarValue[] inputs, ScalarResult output)
    {
        if (_ids.Count == 0) return;
        var operation = AtenOperations.BindScalar(schema, inputs);
        string ports = output.Second is { } second ? $"{output.First.Type} {second.Type}" : output.First.Type.ToString();
        Managed(schema, "ManagedScalar", operation.Function.ToString(), string.Join(" ", inputs.Select(v => v.Type)),
            ports, writer =>
            {
                Write(writer, output.First);
                if (output.Second is { } next) Write(writer, next);
            });

        static void Write(BinaryWriter writer, ScalarValue v)
        {
            writer.Write((byte)v.Type);
            switch (v.Type)
            {
                case ScalarType.Bool: writer.Write(v.Boolean); break;
                case ScalarType.Int64: writer.Write(v.Integer); break;
                case ScalarType.Float64: writer.Write(v.Real); break;
                case ScalarType.Complex128:
                    writer.Write(v.Number.Real);
                    writer.Write(v.Number.Imaginary);
                    break;
                default: throw new InvalidDataException("Unexpected numeric result.");
            }
        }
    }

    public void Property(LibrarySchema schema, TensorMetadata[] inputs, TensorPropertyValue result)
    {
        if (_ids.Count == 0) return;
        var operation = AtenOperations.PropertyKind(AtenOperations.PositionalSchema(schema) ?? schema) ?? throw new InvalidDataException();
        string ports = string.Join(" ", inputs.Select(x => (x.IsCoo ? "COO" : x.Specification.IsAffineQuantized ? "Q" : "") + x.Specification.Type +
            "[" + string.Join(",", x.Specification.Dimensions) + "]"));
        string output = result.Parameters.HasValue ? "Float64 Int64" : result.Scheme.HasValue ? "QScheme" :
            result.IsVector ? $"Int64[{result.Vector.Length}]" : result.Scalar.Type.ToString();
        Managed(schema, "ManagedProperty", operation.ToString(), ports, output, writer =>
        {
            if (result.IsVector)
            {
                writer.Write(result.Vector.Length);
                foreach (long axis in result.Vector) writer.Write(axis);
            }
            else if (result.Scheme is { } scheme) writer.Write(scheme.ToString());
            else if (result.Parameters is { } parameters)
            {
                writer.Write(parameters.Scale);
                writer.Write((long)parameters.ZeroPoint);
            }
            else if (result.Scalar.Type == ScalarType.Bool) writer.Write(result.Scalar.Boolean);
            else if (result.Scalar.Type == ScalarType.Float64) writer.Write(result.Scalar.Real);
            else if (result.Scalar.Type == ScalarType.Complex128)
            {
                writer.Write(result.Scalar.Number.Real);
                writer.Write(result.Scalar.Number.Imaginary);
            }
            else writer.Write(result.Scalar.Integer);
        });
    }

    private void Managed(LibrarySchema schema, string provider, string steps, string inputs, string outputs,
        Action<BinaryWriter> write)
    {
        CheckPrevious();
        _signature = _ids[schema];
        _start = _rows.Count;
        using var buffer = new MemoryStream(40);
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        write(writer);
        writer.Flush();
        string digest = Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
        _rows.Add(new(_signature, 1, RegionPhase.Inference.ToString(), inputs, steps, outputs,
            Processor.Cpu.ToString(), provider, 0, "Reference", digest));
    }

    public void Complete(string suite)
    {
        FinishBatch(suite);
        // A targeted rerun never replaces the complete proof used for release.
        if (IsRetry || _ids.Count == 0) return;
        CheckPrevious();
        if (_rows.Count == 0) throw new InvalidDataException("Empty signature evidence suite.");
        string revision = Revision.Value;
        var document = new
        {
            Revision = revision,
            Suite = suite,
            Runtime = typeof(OrtEnv).Assembly.GetName().Version!.ToString(),
            ManagedRuntime = Environment.Version.ToString(),
            Rows = _rows
        };
        Directory.CreateDirectory(_directory!);
        string destination = Path.Combine(_directory!, suite + ".json");
        using (var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            JsonSerializer.Serialize(stream, document);
        if (_rows.Any(r => r.Status == "Mismatch"))
            throw new InvalidDataException($"Accelerator result mismatch in {suite}.");
    }

    private sealed record Row(string Signature, int Sample, string Phase, string Inputs, string Steps, string Outputs,
        string Processor, string Provider, int Device, string Status, string Sha256);
}
