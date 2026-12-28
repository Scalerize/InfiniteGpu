using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using InfiniteGPU.Compute.Operators;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>One pure ai.onnx.preview.training update. The caller supplies and receives
/// the optimizer state explicitly. No worker-local optimizer or implicit parameter writes.</summary>
internal static class PortableOptimizers
{
    internal const string Domain = OnnxOperations.TrainingDomain;
    internal static bool Supports(string name, string? domain) =>
        domain == Domain && name is "Adagrad" or "Adam" or "Momentum";

    internal static void Expand(NodeProto node, ILibrarySchemas schemas, IReadOnlyDictionary<string, long> versions,
        KernelTypes types, GraphNames names, List<NodeProto> nodes, CancellationToken token)
    {
        if (versions.GetValueOrDefault(Domain) != 1 || !Supports(node.OpType, node.Domain) ||
            schemas.Onnx(OperatorKey.Onnx(Domain, node.OpType, 1)) is not { Since: 1, Deprecated: false, WritesState: false } schema ||
            !OnnxOperations.IsComposition(schema))
            throw Unsupported();
        string domain = versions.ContainsKey("") ? "" : "ai.onnx";
        if (versions.GetValueOrDefault(domain) < 12) throw Unsupported();

        schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
        int width = node.OpType == "Adam" ? 4 : 3;
        int count = (node.Input.Count - 2) / width;
        if (count < 1 || 2 + count * width != node.Input.Count || node.Output.Count != (width - 1) * count ||
            node.Output.Any(string.IsNullOrEmpty) || node.Input.Any(string.IsNullOrEmpty) ||
            types.Resolve(node.Input[0]) is not (1 or 11) || types.Resolve(node.Input[1]) != 7 ||
            types.FixedDimensions(node.Input[0]) is not [] || types.FixedDimensions(node.Input[1]) is not [])
            throw Unsupported();

        var options = ReadOptions(node, schema);
        var expression = new OnnxExpression(domain, names, nodes);
        var arithmetic = new Dictionary<int, Update>();
        for (int i = 0; i < count; ++i)
        {
            token.ThrowIfCancellationRequested();
            string Input(int group) => node.Input[2 + group * count + i];
            string Output(int group) => node.Output[group * count + i];
            string parameter = Input(0);
            int type = types.Resolve(parameter);
            if (type is not (1 or 11)) throw Unsupported();
            for (int j = 1; j < width; ++j)
                if (types.Resolve(Input(j)) != type || !types.SameShape(parameter, Input(j))) throw Unsupported();
            for (int j = 0; j < width - 1; ++j)
                types.Inherit(Output(j), parameter);

            if (!arithmetic.TryGetValue(type, out var update))
            {
                string rate = node.Input[0];
                if (types.Resolve(rate) != type) rate = expression.Cast(rate, type);
                arithmetic.Add(type, update = new(expression, type, rate, node.Input[1], node.OpType, options));
            }
            update.Apply(parameter, Input(1), Input(2), Output(0), Output(1),
                width == 4 ? Input(3) : null, width == 4 ? Output(2) : null);
        }
    }

    private sealed record Options(float Norm, float Alpha, float Beta, float Decay, float Epsilon, float Post,
        bool Nesterov);

    private static Options ReadOptions(NodeProto node, LibrarySchema schema)
    {
        Dictionary<string, float> values = new(StringComparer.Ordinal);
        bool nesterov = false;
        foreach (var attribute in node.Attribute)
        {
            var entry = schema.Attributes.FirstOrDefault(a => a.Name == attribute.Name) ?? throw Unsupported();
            if (entry.Type == "FLOAT" && attribute is { Type: AttributeProto.Types.AttributeType.Float, HasF: true } &&
                float.IsFinite(attribute.F)) values.Add(attribute.Name, attribute.F);
            else if (entry.Type == "STRING" && attribute is { Type: AttributeProto.Types.AttributeType.String, HasS: true })
                nesterov = attribute.S.ToStringUtf8() switch
                {
                    "standard" => false, "nesterov" => true, _ => throw Unsupported()
                };
            else throw Unsupported();
        }
        foreach (var a in schema.Attributes)
            if (a is { Type: "FLOAT", Default: { } literal } && !values.ContainsKey(a.Name))
                values.Add(a.Name, float.Parse(literal, NumberStyles.Float, CultureInfo.InvariantCulture));

        return new(values["norm_coefficient"], values.GetValueOrDefault("alpha"), values.GetValueOrDefault("beta"),
            values.GetValueOrDefault("decay_factor"), values.GetValueOrDefault("epsilon"),
            values.GetValueOrDefault("norm_coefficient_post"), nesterov);
    }

    private static NotSupportedException Unsupported() => new(
        "Use an ONNX training update v1 with scalar rate and step, matching float or double states and declared dimensions.");

    private sealed class Update
    {
        private readonly OnnxExpression _graph;
        private readonly int _type;
        private readonly string _operation;
        private readonly Options _options;
        private readonly Dictionary<double, string> _scalars = [];
        private readonly string _rate;
        private readonly string? _gradientScale;

        internal Update(OnnxExpression graph, int type, string rate, string step, string operation, Options options)
        {
            _graph = graph;
            _type = type;
            _operation = operation;
            _options = options;
            _rate = rate;
            if (operation == "Adagrad")
            {
                if (options.Decay != 0)
                    _rate = Div(rate, Add(Number(1), Mul(graph.Cast(step, type), Number(options.Decay))));
                return;
            }

            var active = graph.Call("Greater", [step, graph.Long(0)]);
            if (operation == "Momentum")
            {
                _gradientScale = graph.Call("Where", [active, Number(options.Beta), Number(1)]);
                return;
            }

            // Select a safe exponent before division. At step zero the uncorrected rate is used.
            string t = graph.Call("Where", [active, graph.Cast(step, type), Number(1)]);
            string Correction(float factor) => Sub(Number(1), graph.Call("Pow", [Number(factor), t]));
            var corrected = Div(Mul(rate, Sqrt(Correction(options.Beta))), Correction(options.Alpha));
            _rate = graph.Call("Where", [active, corrected, rate]);
        }

        internal void Apply(string x, string gradient, string state, string result, string next,
            string? variance, string? nextVariance)
        {
            var o = _options;
            var g = o.Norm == 0 ? gradient : Add(Mul(Number(o.Norm), x), gradient);
            switch (_operation)
            {
                case "Adagrad":
                    _graph.Assign(next, "Add", [state, Mul(g, g)]);
                    _graph.Assign(result, "Sub", [x, Div(Mul(_rate, g), Denominator(next))]);
                    break;
                case "Momentum":
                    _graph.Assign(next, "Add", [Mul(Number(o.Alpha), state), Mul(_gradientScale!, g)]);
                    var direction = o.Nesterov ? Add(g, Mul(Number(o.Alpha), next)) : next;
                    _graph.Assign(result, "Sub", [x, Mul(_rate, direction)]);
                    break;
                case "Adam":
                    Average(next, state, g, o.Alpha);
                    Average(nextVariance!, variance!, Mul(g, g), o.Beta);
                    var delta = Mul(_rate, Div(next, Denominator(nextVariance!)));
                    if (o.Post == 0) _graph.Assign(result, "Sub", [x, delta]);
                    else _graph.Assign(result, "Mul", [Number(1d - o.Post), Sub(x, delta)]);
                    break;
            }
        }

        private string Number(double value)
        {
            if (!_scalars.TryGetValue(value, out var port))
                _scalars.Add(value, port = _graph.Constant(_type == 1
                    ? new TensorProto { DataType = 1, FloatData = { (float)value } }
                    : new TensorProto { DataType = 11, DoubleData = { value } }));
            return port;
        }

        private void Average(string output, string previous, string value, float factor) =>
            _graph.Assign(output, "Add", [Mul(Number(factor), previous), Mul(Number(1d - factor), value)]);

        private string Denominator(string h) => Add(Sqrt(h), Number(_options.Epsilon));
        private string Sqrt(string x) => _graph.Call("Sqrt", [x]);
        private string Mul(string a, string b) => _graph.Call("Mul", [a, b]);
        private string Add(string a, string b) => _graph.Call("Add", [a, b]);
        private string Sub(string a, string b) => _graph.Call("Sub", [a, b]);
        private string Div(string a, string b) => _graph.Call("Div", [a, b]);
    }
}
