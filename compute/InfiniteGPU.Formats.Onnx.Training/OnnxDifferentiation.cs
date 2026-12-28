using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Training;

internal sealed record DifferentiatedProgram(byte[] Graph, byte[] Manifest);

/// <summary>First-order reverse mode for ONNX objectives. Only standard ONNX operators leave the requester.
/// Trainable initializers remain overrideable inputs so all forward and backward regions can share a checkpoint.</summary>
internal sealed partial class OnnxDifferentiation : ReverseGraph
{
    private static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private OnnxDifferentiation(ModelProto model, CancellationToken token) :
        base(model.Graph, (int)model.OpsetImport[0].Version, new GraphNames(model.Graph, token), token)
    {
    }

    internal static DifferentiatedProgram Derive(byte[] source, LossObjective objective, IReadOnlyList<string> parameters,
        IReadOnlyList<string> inputGradients, ReadOnlySpan<byte> request, long maximum, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (source.Length == 0 || source.Length > maximum || maximum <= 0 ||
            parameters.Count is < 1 or > OnnxEnvelope.MaxEndpoints ||
            parameters.Distinct(StringComparer.Ordinal).Count() != parameters.Count ||
            inputGradients.Distinct(StringComparer.Ordinal).Count() != inputGradients.Count) throw Invalid();
        var model = new OnnxEnvelope(true, false, ct).Read(source);
        if (model.IrVersion is < 4 or > 10 || model.OpsetImport is not [{ Domain: "", Version: >= 13 and <= 21 }] ||
            model.Graph.SparseInitializer.Count != 0) throw Unsupported();

        var compiler = new OnnxDifferentiation(model, ct);
        var (inputs, outputs, state) = compiler.Build(objective, parameters, inputGradients);
        ct.ThrowIfCancellationRequested();
        if (model.CalculateSize() > maximum) throw OnnxEnvelope.Limits();
        byte[] graph = model.ToByteArray();
        var manifest = new CaptureManifest(1, "onnx", "gradients",
            new("onnx", Convert.ToHexStringLower(SHA256.HashData(source)), null), inputs, outputs, [],
            new("model.onnx", graph.Length, Convert.ToHexStringLower(SHA256.HashData(graph)), compiler._opset, model.IrVersion))
        {
            RequestSha256 = Convert.ToHexStringLower(SHA256.HashData(request)),
            Capture = new("InfiniteGPU.OnnxDifferentiation", null) { Objective = objective },
            Parameters = state
        };
        byte[] proof = JsonSerializer.SerializeToUtf8Bytes(manifest, Protocol);
        OnnxCapture.Check(model, CaptureManifest.Verify(proof, graph));
        return new(graph, proof);
    }

    private (CapturePort[] Inputs, CapturePort[] Outputs, ModuleTensor[] State) Build(LossObjective objective,
        IReadOnlyList<string> parameters, IReadOnlyList<string> inputGradients)
    {
        var tensors = new Dictionary<string, TensorProto>(StringComparer.Ordinal);
        foreach (var t in _graph.Initializer)
        {
            if (t.Name.Length == 0 || !tensors.TryAdd(t.Name, t) || t.DataLocation != TensorProto.Types.DataLocation.Default ||
                t.ExternalData.Count > 0) throw Invalid();
            _fixed[t.Name] = t.Dims.ToArray();
            _ranks[t.Name] = t.Dims.Count;
        }
        var data = _graph.Input.Where(v => !tensors.ContainsKey(v.Name)).ToList();
        if (data.Count == 0 || data.Count + parameters.Count + 1 > OnnxEnvelope.MaxEndpoints ||
            _graph.Output.Count + inputGradients.Count + parameters.Count + 1 > OnnxEnvelope.MaxEndpoints)
            throw Invalid();

        var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
        var inputs = new List<CapturePort>();
        var state = new List<ModuleTensor>();
        _graph.Input.Clear();
        for (int i = 0; i < parameters.Count; i++)
        {
            string key = parameters[i];
            if (!tensors.TryGetValue(key, out var tensor) || tensor.DataType != (int)ScalarType.Float32 ||
                tensor.Dims.Any(d => d < 1)) throw Invalid();
            string name = PortName("parameter", i);
            mapping.Add(key, name);
            tensor.Name = name;
            _fixed[name] = _fixed[key];
            _ranks[name] = tensor.Dims.Count;
            var dims = tensor.Dims.Select(d => new Axis(d)).ToArray();
            inputs.Add(new(name, "parameter", "float32", dims, key, Default: true));
            state.Add(new(key, "float32", dims, true, []));
            _active.Add(name);
            _graph.Input.Add(Port(name, ScalarType.Float32, dims));
        }
        foreach (string key in inputGradients)
        {
            if (!data.Any(p => p.Name == key && p.Type?.TensorType?.ElemType == (int)ScalarType.Float32))
                throw Invalid();
            _active.Add(key);
        }
        foreach (var node in _graph.Node)
        {
            _token.ThrowIfCancellationRequested();
            if (node.Domain != "" || node.Attribute.Any(a => a.G != null || a.Graphs.Count != 0)) throw Unsupported();
            for (int i = 0; i < node.Input.Count; i++)
                if (mapping.TryGetValue(node.Input[i], out var renamed)) node.Input[i] = renamed;
        }
        if (_graph.Output.Any(v => mapping.ContainsKey(v.Name))) throw Unsupported();
        _graph.ValueInfo.Clear();
        string loss = AddObjective(data, objective);
        _graph.Input.Add(data);
        foreach (var value in data)
        {
            var port = Describe(value, "input");
            inputs.Add(port);
            _ranks[value.Name] = port.Shape.Length;
            if (port.Shape.All(d => d.Size.HasValue)) _fixed[value.Name] = port.Shape.Select(d => d.Size!.Value).ToArray();
            if (port.Shape.Length is >= 3 and <= 5 && port.Shape.Skip(1).All(d => d.Size > 0))
            {
                // A fixed sentinel for shape arithmetic only. Generated kernels use the runtime batch.
                _spatial[value.Name] = [1L, .. port.Shape.Skip(1).Select(d => d.Size!.Value)];
            }
        }
        var outputs = _graph.Output.Select(p => Describe(p, p.Name == loss ? "loss" : "output")).ToList();
        Differentiate(loss);
        for (int i = 0; i < parameters.Count; i++) Export(inputs[i], "gradient", i, outputs);
        for (int i = 0; i < inputGradients.Count; i++)
            Export(inputs.Single(p => p.Name == inputGradients[i]), "inputGradient", i, outputs);
        return (inputs.ToArray(), outputs.ToArray(), state.ToArray());
    }

    private void Export(CapturePort input, string prefix, int index, List<CapturePort> outputs)
    {
        if (!_gradients.TryGetValue(input.Name, out var gradient)) throw Invalid();
        string name = PortName(prefix, index);
        Append(new NodeProto { OpType = "Identity", Input = { gradient }, Output = { name } });
        _graph.Output.Add(Port(name, ScalarType.Float32, input.Shape));
        outputs.Add(new(name, "gradient", input.Dtype, input.Shape, input.Parameter,
            input.Parameter == null ? input.Name : null));
    }

    private string PortName(string prefix, int index)
    {
        string name = FormattableString.Invariant($"{prefix}{index}");
        return _names.TryReserve(name) ? name : _names.Fresh(prefix);
    }
}
