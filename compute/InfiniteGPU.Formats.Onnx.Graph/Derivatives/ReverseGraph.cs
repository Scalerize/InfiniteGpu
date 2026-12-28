using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx.Graph;
using global::Onnx;
using AttributeKind = global::Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx.Training;

internal sealed class ArchitectureDerivativeRequiredException() :
    NotSupportedException("This operator or shape needs a verified derivative from the architecture exporter.");

/// <summary>First-order reverse mode shared by training capture and ONNX Gradient.
/// The caller defines the independent values and their shapes before differentiating.</summary>
internal abstract partial class ReverseGraph
{
    protected readonly GraphProto _graph;
    protected readonly GraphNames _names;
    protected readonly CancellationToken _token;
    protected readonly int _opset;
    protected readonly HashSet<string> _active = new(StringComparer.Ordinal);
    protected readonly Dictionary<string, string> _gradients = new(StringComparer.Ordinal);
    protected readonly Dictionary<string, int> _ranks = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> _constants = [];
    private readonly Dictionary<string, string> _shapes = new(StringComparer.Ordinal);
    protected readonly Dictionary<string, long[]> _fixed = new(StringComparer.Ordinal);
    private int _remaining;

    protected ReverseGraph(GraphProto graph, int opset, GraphNames names, CancellationToken token)
    {
        _token = token;
        _graph = graph;
        _opset = opset;
        _names = names;
        _remaining = OnnxEnvelope.MaxNodes - graph.Node.Count;
    }

    protected void Differentiate(string loss, bool requireScalar = false)
    {
        int forward = _graph.Node.Count;
        for (int i = 0; i < forward; i++)
        {
            _token.ThrowIfCancellationRequested();
            Mark(_graph.Node[i]);
        }
        if (!_active.Contains(loss) || requireScalar && Rank(loss) != 0) throw Invalid();
        _gradients.Add(loss, Number(1));
        for (int i = forward - 1; i >= 0; i--)
        {
            _token.ThrowIfCancellationRequested();
            var node = _graph.Node[i];
            if (node.Output.Skip(1).Any(_gradients.ContainsKey)) throw Unsupported();
            if (node.Output.Count != 0 && _gradients.TryGetValue(node.Output[0], out var adjoint))
                Backward(node, adjoint);
        }
    }

    protected void Append(NodeProto node)
    {
        if (--_remaining < 0) throw OnnxEnvelope.Limits();
        _graph.Node.Add(node);
    }

    protected string Emit(string operation, params string[] inputs) => Emit(operation, inputs, []);

    private string Emit(string operation, string[] inputs, params AttributeProto[] attributes)
    {
        string output = _names.NewNode("grad");
        Append(new NodeProto
        {
            OpType = operation, Input = { inputs }, Output = { output }, Attribute = { attributes }
        });
        return output;
    }

    private string Constant(TensorProto tensor)
    {
        if (_graph.Initializer.Count >= OnnxEnvelope.MaxNodes) throw OnnxEnvelope.Limits();
        tensor.Name = _names.Fresh("constant");
        _graph.Initializer.Add(tensor);
        return tensor.Name;
    }

    private string Number(float value)
    {
        if (!float.IsFinite(value)) throw Invalid();
        int key = BitConverter.SingleToInt32Bits(value);
        if (_constants.TryGetValue(key, out string? name)) return name;
        name = Constant(new TensorProto { DataType = (int)ScalarType.Float32, FloatData = { value } });
        _constants.Add(key, name);
        return name;
    }

    private string Integers(params long[] values) => Constant(new TensorProto
        { DataType = (int)ScalarType.Int64, Dims = { values.Length }, Int64Data = { values } });

    private string Shape(string value)
    {
        if (!_shapes.TryGetValue(value, out var name))
            _shapes.Add(value, name = Emit("Shape", value));
        return name;
    }

    protected static AttributeProto Int(string name, long value) =>
        new() { Name = name, Type = AttributeKind.Int, I = value };

    private static AttributeProto Ints(string name, long[] values) =>
        new() { Name = name, Type = AttributeKind.Ints, Ints = { values } };

    private static long Integer(NodeProto node, string name, long fallback = 0) =>
        node.Attribute.SingleOrDefault(a => a.Name == name)?.I ?? fallback;

    private string Float(string operand) => Emit("Cast", [operand], Int("to", (int)ScalarType.Float32));

    private int Rank(string name) => _ranks.TryGetValue(name, out int rank) ? rank : throw Unsupported();

    private string Reshape(string value, string shape) => _opset >= 14
        ? Emit("Reshape", [value, shape], Int("allowzero", 1)) : Emit("Reshape", value, shape);

    private string Transpose(string value, int rank)
    {
        if (rank < 2) throw Unsupported();
        var axes = Enumerable.Range(0, rank).Select(i => (long)i).ToArray();
        (axes[^2], axes[^1]) = (axes[^1], axes[^2]);
        return Emit("Transpose", [value], Ints("perm", axes));
    }

    protected static InvalidDataException Invalid() =>
        new("The selected ONNX objective requires a differentiable path to every requested parameter.");
    protected static ArchitectureDerivativeRequiredException Unsupported() => new();
}
