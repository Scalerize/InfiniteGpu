using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>FP4 is a logical type in the source. Its 4-bit lanes are an internal
/// UINT4 representation only after proving how every producer and consumer uses them.
/// KernelTypes continues to describe the original graph throughout this pass.</summary>
internal sealed partial class PortableFloat4(KernelTypes types, GraphNames names, List<NodeProto> nodes)
{
    internal const int Element = (int)ScalarType.Float4E2M1;
    private const int Storage = (int)ScalarType.UInt4;
    private readonly HashSet<string> _packed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _typed = new(StringComparer.Ordinal);

    internal static PortableFloat4? Create(GraphProto graph, IEnumerable<ValueInfoProto>? inputs,
        KernelTypes scope, bool nested, GraphNames allocator, List<NodeProto> rewritten, CancellationToken token)
    {
        static bool Declared(ValueInfoProto value) => value.Type?.TensorType?.ElemType == Element;
        if (!graph.Initializer.Any(t => t.DataType == Element) &&
            !graph.SparseInitializer.Any(t => t.Values.DataType == Element) &&
            !graph.ValueInfo.Any(Declared) && !graph.Input.Any(Declared) && !graph.Output.Any(Declared) &&
            !graph.Node.Any(DeclaresElement)) return null;

        if (nested || (inputs ?? graph.Input).Any(Declared) || graph.Output.Any(Declared) ||
            graph.SparseInitializer.Any(t => t.Values.DataType == Element)) throw Unsupported();
        var result = new PortableFloat4(scope, allocator, rewritten);
        foreach (var t in graph.Initializer)
        {
            token.ThrowIfCancellationRequested();
            if (t.DataType == Element && !result._packed.Add(t.Name)) throw Invalid();
        }
        return result;
    }

    private static bool DeclaresElement(NodeProto node) => node.Attribute.Any(a =>
        a.Name is "to" or "dtype" or "output_dtype" && a.I == Element || a.T?.DataType == Element ||
        a.SparseTensor?.Values?.DataType == Element || a.Tensors.Any(t => t.DataType == Element));

    private bool Related(NodeProto node) => DeclaresElement(node) ||
        node.Input.Any(k => types.Resolve(k) == Element) || node.Output.Any(k => types.Resolve(k) == Element);

    internal void RequireUnrelated(NodeProto node)
    {
        if (Related(node)) throw Unsupported();
    }

    internal bool TryExpand(NodeProto node, LibrarySchema schema)
    {
        // A declared Cast result or tensor constant is a real CastLike witness
        // even if its only consumer uses the type and never its contents.
        if (schema.Domain == "" && node.Output is [{ Length: > 0 } key])
        {
            if (node.OpType == "Cast" && node.Input is [{ Length: > 0 } from] &&
                node.Attribute.Any(a => a is { Name: "to", HasI: true, Type: AttributeProto.Types.AttributeType.Int }
                    && a.I == types.Resolve(key)))
            {
                _typed.Add(key);
                types.InheritShape(key, from);
            }
            if (node.OpType == "Constant" && node.Attribute is [{ Name: "value", T: { } t }] &&
                t.DataType == types.Resolve(key)) _typed.Add(key);
        }
        if (!Related(node)) return false;
        if (schema is not { Domain: "", Deprecated: false, WritesState: false, Since: >= 23 } ||
            node.Output is not [{ Length: > 0 } output]) throw Unsupported();

        // A type hint alone is not proof of an incoming packed value.
        foreach (string input in node.Input)
            if (input.Length != 0 && _packed.Contains(input) != (types.Resolve(input) == Element)) throw Invalid();

        int target = types.Resolve(output);
        if (target == Element && !_packed.Add(output)) throw Invalid();
        if (node.OpType == "Constant")
        {
            if (target != Element || node.Input.Count != 0 || node.Attribute is not
                [{ Name: "value", Type: AttributeProto.Types.AttributeType.Tensor, T.DataType: Element }])
                throw Invalid();
            var value = node.Clone();
            value.Attribute[0].T.DataType = Storage;
            nodes.Add(value);
            return true;
        }

        if (node.OpType is not ("Cast" or "CastLike" or "DequantizeLinear" or "QuantizeLinear"))
            throw Unsupported();
        LowPrecision.Check(node, schema, target);
        for (int i = 0; i < node.Input.Count; i++)
            if (node.Input[i].Length > 0)
                ShapeInference.ValidateConversionType(schema, schema.Inputs[i], types.Resolve(node.Input[i]));
        ShapeInference.ValidateConversionType(schema, schema.Outputs[0], target);
        types.InheritShape(output, node.Input[0]);

        int source = types.Resolve(node.Input[0]);
        var expr = new OnnxExpression(node.Domain, names, nodes);
        if (node.OpType is "QuantizeLinear" or "DequantizeLinear")
            Quantization(expr, node, source, target);
        else
        {
            if (node.OpType == "CastLike" && (types.Resolve(node.Input[1]) != target ||
                !types.IsSource(node.Input[1]) && !_typed.Contains(node.Input[1])))
                throw Unsupported();
            if (source == Element && target == Element)
                expr.Assign(output, "Identity", [node.Input[0]]);
            else if (source == Element && Floating(target))
                FloatingResult(expr, Decode(expr, node.Input[0]), output, target);
            else if (target == Element && Floating(source))
                Encode(expr, ToFloat(expr, node.Input[0], source), output);
            else throw Unsupported();
        }
        return true;
    }

    internal void VerifyScope(GraphProto graph, CancellationToken token)
    {
        if (graph.Output.Any(v => _packed.Contains(v.Name))) throw Unsupported();
        foreach (var node in graph.Node)
        {
            token.ThrowIfCancellationRequested();
            foreach (var attribute in node.Attribute)
                if (attribute.Graphs.Count != 0 || attribute.G is { } body &&
                    _packed.Overlaps(ConditionalBranches.Captures(body, 1, token))) throw Unsupported();
        }
    }

    internal IEnumerable<TensorProto> Weights(GraphProto graph, CancellationToken token)
    {
        if (graph.Initializer.Count > OnnxEnvelope.MaxNodes - _constants.Count) throw OnnxEnvelope.Limits();
        foreach (var weight in graph.Initializer)
        {
            token.ThrowIfCancellationRequested();
            if (weight.DataType != Element) { yield return weight; continue; }
            // RawData is an immutable ByteString. Cloning the header preserves it,
            // external offsets and typed low/high lanes without unpacking a matrix.
            var alias = weight.Clone();
            alias.DataType = Storage;
            yield return alias;
        }
        foreach (var constant in _constants) yield return constant;
    }

    internal IEnumerable<ValueInfoProto> Annotations(GraphProto graph, CancellationToken token)
    {
        Dictionary<string, long>? symbols = null;
        foreach (var item in graph.ValueInfo)
        {
            token.ThrowIfCancellationRequested();
            int declared = item.Type?.TensorType?.ElemType ?? 0;
            if (!_packed.Contains(item.Name))
            {
                if (declared == Element) throw Invalid();
                yield return item;
                continue;
            }
            if (declared is not (0 or Element) || item.Type is
                { ValueCase: not (TypeProto.ValueOneofCase.None or TypeProto.ValueOneofCase.TensorType) }) throw Invalid();
            var alias = item.Clone();
            alias.Type ??= new();
            alias.Type.TensorType ??= new();
            alias.Type.TensorType.ElemType = Storage;
            // Intermediate declarations are bound at their producing node.
            // An initializer has no such node, so bind its optional hints here.
            if (alias.Type.TensorType.Shape != null && types.IsSource(item.Name) &&
                types.FixedDimensions(item.Name) is { } shape)
                TensorLayout.Bind(alias, new(Storage, shape), symbols ??= new(StringComparer.Ordinal));
            yield return alias;
        }
    }

    private static InvalidDataException Invalid() => new("An ONNX FLOAT4E2M1 declaration disagrees with its operands.");
    private static NotSupportedException Unsupported() => new(
        "Use internal FLOAT4E2M1 Cast or linear quantization with proven floating-point types and scale geometry at opset 23 or later.");
}
