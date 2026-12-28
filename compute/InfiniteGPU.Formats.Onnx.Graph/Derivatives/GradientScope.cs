using System.Text;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using global::Onnx;
using Attr = global::Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Resolve the exact, earlier subgraph named by a first-order ONNX Gradient.
/// Names and type witnesses are local to this graph. No parent capture or worker state is consulted.</summary>
internal sealed class GradientScope
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly GraphProto _source;
    private readonly ILibrarySchemas _schemas;
    private readonly LibrarySchema _schema;
    private readonly KernelTypes _types;
    private readonly GraphNames _names;
    private readonly CancellationToken _token;
    private readonly int _opset;
    private readonly Dictionary<string, int> _producers = new(StringComparer.Ordinal);
    private int _position;
    private int _remaining = OnnxEnvelope.MaxNodes;

    internal static bool Supports(string name, string? domain) =>
        name == "Gradient" && domain == OnnxOperations.TrainingDomain;

    internal GradientScope(GraphProto source, ILibrarySchemas schemas, IReadOnlyDictionary<string, long> versions,
        KernelTypes types, GraphNames names, CancellationToken token)
    {
        if (versions.GetValueOrDefault(OnnxOperations.TrainingDomain) != 1 ||
            versions.GetValueOrDefault("") is not (>= 13 and <= 21) ||
            schemas.Onnx(new(OnnxOperations.TrainingDomain, "Gradient", 1)) is not { } schema ||
            !OnnxOperations.IsComposition(schema)) throw OperatorAdmission.Unsupported();
        _source = source;
        _schemas = schemas;
        _schema = schema;
        _types = types;
        _names = names;
        _token = token;
        _opset = (int)versions[""];
    }

    internal void Expand(NodeProto node, List<NodeProto> nodes, List<TensorProto> parameters)
    {
        _schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
        if (node.Attribute.Count is not (2 or 3) || node.Attribute.Any(a =>
                a.RefAttrName.Length != 0 || a.Name is not ("xs" or "zs" or "y")) ||
            node.Output.Count == 0 || node.Output.Any(string.IsNullOrEmpty)) throw Invalid();
        var xs = Arguments(node, "xs", optional: false);
        var zs = Arguments(node, "zs", optional: true);
        if (node.Attribute.SingleOrDefault(a => a.Name == "y") is not { Type: Attr.String, HasS: true } target ||
            xs.Length != node.Output.Count || xs.Length + zs.Length != node.Input.Count) throw Invalid();
        Reserve(node.Input.Count);
        string loss = Name(target.S);
        string[] names = [.. xs, .. zs];
        var boundary = names.ToHashSet(StringComparer.Ordinal);
        if (boundary.Count != names.Length || boundary.Contains(loss)) throw Invalid();

        // Only antecedents in this scope can contribute. Index each edge once across all
        // Gradient calls and bound the combined cost of tracing their dependencies.
        while (_position < _source.Node.Count && !ReferenceEquals(_source.Node[_position], node))
        {
            _token.ThrowIfCancellationRequested();
            foreach (string output in _source.Node[_position].Output)
                if (output.Length != 0 && !_producers.TryAdd(output, _position)) throw Invalid();
            ++_position;
        }
        if (_position == _source.Node.Count) throw Invalid();

        var used = new HashSet<string>(StringComparer.Ordinal);
        var selected = Trace([loss], name =>
        {
            if (!boundary.Contains(name)) return false;
            used.Add(name);
            return true;
        });
        if (!used.SetEquals(boundary)) throw Invalid();
        var shapes = Bind(names, node, boundary);
        var program = new GradientProgram(_opset, _names, _token);
        program.Build(node, names, shapes, loss, selected.Select(i => _source.Node[i]), nodes, parameters);
        if (nodes.Count > OnnxEnvelope.MaxNodes || parameters.Count > OnnxEnvelope.MaxNodes - _source.Initializer.Count)
            throw OnnxEnvelope.Limits();
    }

    private SortedSet<int> Trace(IEnumerable<string> roots, Func<string, bool> stop, HashSet<string>? exclude = null)
    {
        var selected = new SortedSet<int>();
        var pending = new Stack<string>(roots);
        while (pending.TryPop(out string? name))
        {
            _token.ThrowIfCancellationRequested();
            if (stop(name)) continue;
            if (!_producers.TryGetValue(name, out int index)) throw Invalid();
            if (!selected.Add(index)) continue;
            var step = _source.Node[index];
            Reserve(step.Input.Count);
            if (step.Domain.Length != 0 || step.Output.Count != 1 || step.Input.Count == 0 ||
                step.Input.Any(string.IsNullOrEmpty) || step.Attribute.Any(a => a.Type is not
                    (Attr.Int or Attr.Ints or Attr.Float) || a.Ints.Count > 64 || a.RefAttrName.Length != 0) ||
                _schemas.Onnx(new("", step.OpType, _opset)) is not { Deprecated: false, WritesState: false } signature)
                throw OperatorAdmission.Unsupported();
            signature.CheckCall(step.Input, step.Output, step.Attribute.Select(a => a.Name));
            foreach (var attribute in step.Attribute)
            {
                string? type = signature.Attributes.FirstOrDefault(a => a.Name == attribute.Name)?.Type;
                bool valid = (type, attribute) switch
                {
                    ("INT", { Type: Attr.Int, HasI: true }) => true,
                    ("INTS", { Type: Attr.Ints }) => true,
                    ("FLOAT", { Type: Attr.Float, HasF: true }) => float.IsFinite(attribute.F),
                    _ => false
                };
                if (!valid) throw Invalid();
            }
            foreach (string input in step.Input)
            {
                if (exclude?.Contains(input) == true ||
                    _producers.TryGetValue(input, out int parent) && parent >= index) throw Invalid();
                pending.Push(input);
            }
        }
        return selected;
    }

    private void Reserve(int inputs)
    {
        // Repeated derivatives sharing a very wide forward expression must not
        // multiply the importer's work without bound.
        if (inputs >= _remaining) throw OnnxEnvelope.Limits();
        _remaining -= inputs + 1;
    }

    private long[][] Bind(string[] names, NodeProto call, HashSet<string> boundary)
    {
        // A subgraph can start at an internal edge. Prove each edge from its
        // predecessors without extending the differentiation through that edge.
        // A formal may not be a function of another formal. Actual values can alias.
        var known = new Dictionary<string, long[]>(StringComparer.Ordinal);
        Resolve(names, boundary);
        Resolve(call.Input, null);
        var shapes = new long[names.Length][];
        for (int i = 0; i < names.Length; ++i)
        {
            long[] shape = known[names[i]];
            if (!shape.AsSpan().SequenceEqual(known[call.Input[i]])) throw Invalid();
            shapes[i] = shape;
        }
        return shapes;

        void Resolve(IEnumerable<string> roots, HashSet<string>? exclude)
        {
            foreach (int index in Trace(roots, IsKnown, exclude))
            {
                _token.ThrowIfCancellationRequested();
                var producer = _source.Node[index];
                string output = producer.Output[0];
                var dimensions = GradientProgram.ShapeOf(producer, known);
                int declaredType = _types.Resolve(output);
                if (declaredType != 0 && declaredType != (int)ScalarType.Float32 ||
                    _types.FixedDimensions(output) is { } declared && !declared.AsSpan().SequenceEqual(dimensions))
                    throw Invalid();
                known.Add(output, dimensions);
            }
        }

        bool IsKnown(string name)
        {
            if (known.ContainsKey(name)) return true;
            if (!_types.IsSource(name)) return false;
            if (_producers.ContainsKey(name) || _types.Resolve(name) != (int)ScalarType.Float32 ||
                _types.FixedDimensions(name) is not { Length: <= 32 } shape || shape.Any(d => d < 1))
                throw OperatorAdmission.Unsupported();
            known.Add(name, shape);
            return true;
        }
    }

    private static string[] Arguments(NodeProto node, string key, bool optional)
    {
        var attr = node.Attribute.SingleOrDefault(a => a.Name == key);
        if (attr == null && optional) return [];
        if (attr is not { Type: Attr.Strings } || !optional && attr.Strings.Count == 0 ||
            attr.Strings.Count > OnnxEnvelope.MaxEndpoints) throw Invalid();
        return attr.Strings.Select(Name).ToArray();
    }

    private static string Name(ByteString value)
    {
        if (value.Length is 0 or > OnnxEnvelope.MaxNameBytes) throw Invalid();
        try { return Utf8.GetString(value.Span); }
        catch (DecoderFallbackException) { throw Invalid(); }
    }

    private static InvalidDataException Invalid() => new("Invalid ONNX Gradient boundary or substitution.");
}
