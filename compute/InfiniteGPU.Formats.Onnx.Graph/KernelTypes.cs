using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using global::Onnx;
using Dimension = global::Onnx.TensorShapeProto.Types.Dimension;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Bind the type variables of a numeric ONNX call without reading a tensor payload.</summary>
internal sealed class KernelTypes
{
    private readonly KernelTypes? _outer;
    private readonly GraphProto _graph;
    private Dictionary<string, TensorShapeProto>? _shapes;
    private Dictionary<string, IReadOnlyList<long>>? _initializerShapes;
    private Dictionary<string, int>? _sources;
    private Dictionary<string, TensorProto>? _fixedParameters;
    private readonly Dictionary<string, int> _types = new(StringComparer.Ordinal);

    internal KernelTypes(GraphProto graph, KernelTypes? outer)
    {
        _outer = outer;
        _graph = graph;
        foreach (var value in graph.Input.Concat(graph.ValueInfo).Concat(graph.Output))
            _types[value.Name] = value.Type?.TensorType?.ElemType ?? 0;
        foreach (var t in graph.Initializer) _types[t.Name] = t.DataType;
        foreach (var t in graph.SparseInitializer) _types[t.Values.Name] = t.Values.DataType;
    }

    internal int Resolve(string name) => _types.TryGetValue(name, out int type) ? type : _outer?.Resolve(name) ?? 0;

    internal TensorProto? FixedParameter(string name)
    {
        if (_fixedParameters == null)
        {
            _fixedParameters = new(StringComparer.Ordinal);
            foreach (var parameter in _graph.Initializer)
                if (!_fixedParameters.TryAdd(parameter.Name, parameter))
                    throw new InvalidDataException("Duplicate initializer name.");
            foreach (var input in _graph.Input) _fixedParameters.Remove(input.Name);
        }
        return _fixedParameters.GetValueOrDefault(name);
    }

    internal bool IsSource(string name)
    {
        // A ValueInfo hint cannot supply or override the type witness removed by CastLike.
        if (_sources == null)
        {
            _sources = new(StringComparer.Ordinal);
            foreach (var input in _graph.Input)
                _sources.TryAdd(input.Name, input.Type?.TensorType?.ElemType ?? 0);
            foreach (var t in _graph.Initializer)
                if (!_sources.TryAdd(t.Name, t.DataType) && _sources[t.Name] != t.DataType)
                    throw new InvalidDataException("A graph input disagrees with its initializer.");
        }
        if (!_sources.TryGetValue(name, out int actual)) return false;
        if (Resolve(name) != actual)
            throw new InvalidDataException("A CastLike operand disagrees with its declared type.");
        return actual > 0;
    }

    // Only operators that need a proof from the declared shapes build this index.
    internal TensorShapeProto? Shape(string name)
    {
        if (!_types.ContainsKey(name)) return _outer?.Shape(name);
        if (_shapes == null)
        {
            _shapes = new(StringComparer.Ordinal);
            foreach (var port in _graph.Input.Concat(_graph.ValueInfo).Concat(_graph.Output))
                if (port.Type?.TensorType?.Shape is { } shape) _shapes[port.Name] = shape;
        }
        return _shapes.GetValueOrDefault(name);
    }

    internal long[]? FixedDimensions(string name)
    {
        if (!_types.ContainsKey(name)) return _outer?.FixedDimensions(name);
        if (_initializerShapes == null)
        {
            _initializerShapes = new(StringComparer.Ordinal);
            foreach (var t in _graph.Initializer) _initializerShapes[t.Name] = t.Dims;
            foreach (var t in _graph.SparseInitializer) _initializerShapes[t.Values.Name] = t.Dims;
            foreach (var node in _graph.Node)
                if (node.Output is [var output] && ConstantInfo(node) is { } info)
                    _initializerShapes[output] = info.Dimensions;
        }
        if (_initializerShapes.TryGetValue(name, out var dimensions)) return dimensions.ToArray();
        if (Shape(name) is not { } shape || shape.Dim.Any(d => d.ValueCase !=
            TensorShapeProto.Types.Dimension.ValueOneofCase.DimValue)) return null;
        return shape.Dim.Select(d => d.DimValue).ToArray();
    }

    internal bool SameShape(string a, string b)
    {
        if (a == b) return true;
        if (Shape(a) is not { Dim: var left } || Shape(b) is not { Dim: var right })
            return FixedDimensions(a) is { } first && FixedDimensions(b) is { } second &&
                first.AsSpan().SequenceEqual(second);
        return left.Count == right.Count && left.Zip(right).All(d => SameExtent(d.First, d.Second));
    }

    internal static bool SameExtent(Dimension a, Dimension b) => a.ValueCase == b.ValueCase && a.ValueCase switch
    {
        Dimension.ValueOneofCase.DimParam => a.DimParam.Length > 0 && a.DimParam == b.DimParam,
        Dimension.ValueOneofCase.DimValue => a.DimValue == b.DimValue,
        _ => false
    };

    internal void Inherit(string output, string source)
    {
        int type = Resolve(source);
        if (_types.TryGetValue(output, out int declared) && declared > 0 && declared != type)
            throw new InvalidDataException("A state update must preserve the declared output type.");
        _types[output] = type;
        InheritShape(output, source);
    }

    internal void InheritShape(string output, string source)
    {
        if (Shape(output) != null) return;
        if (Shape(source) is { } shape) _shapes![output] = shape;
        else if (FixedDimensions(source) is { } fixedShape)
        {
            _shapes![output] = new TensorShapeProto
            {
                Dim = { fixedShape.Select(d => new Dimension { DimValue = d }) }
            };
        }
    }

    internal static string? Variable(SchemaPort[] ports, int slot)
    {
        if (slot < ports.Length) return ports[slot].Homogeneous ? ports[slot].Type : null;
        return ports is [.., { Option: "variadic", Homogeneous: true } last] ? last.Type : null;
    }

    /// <summary>Return only the specific variables for which all operands can safely widen.</summary>
    internal Dictionary<string, (int From, int To)>? Bind(NodeProto node, LibrarySchema schema, KernelPrecision precision)
    {
        Dictionary<string, int>? variables = null;
        for (int i = 0; i < node.Input.Count; i++)
        {
            if (node.Input[i].Length == 0 || Variable(schema.Inputs, i) is not { } variable) continue;
            int type = Resolve(node.Input[i]);
            variables ??= new(StringComparer.Ordinal);
            if (!variables.TryAdd(variable, type) && variables[variable] != type)
                variables[variable] = 0; // Do not turn a mixed, unresolved or invalid call into a valid one.
        }

        for (int i = 0; i < node.Output.Count; i++)
        {
            var name = node.Output[i];
            if (name.Length == 0) continue;
            int type = Result(node, schema, i, variables);
            if (type <= 0) continue;
            if (_types.TryGetValue(name, out int previous) && previous > 0 && previous != type)
                throw new InvalidDataException("A tensor declaration disagrees with the operator's return type.");
            _types[name] = type;
        }

        if (variables == null) return null;
        Dictionary<string, (int From, int To)>? widen = null;
        foreach (var (variable, type) in variables)
        {
            if (type != 16 && !KernelPrecision.IntegerOperand(type)) continue;
            int destination = (int)precision.ComputeType(schema, variable, (ScalarType)type);
            if (destination == type) continue;
            (widen ??= new(StringComparer.Ordinal)).Add(variable, (type, destination));
        }
        return widen;
    }

    private static (int Type, IReadOnlyList<long> Dimensions)? ConstantInfo(NodeProto node)
    {
        if (node.Domain is not ("" or "ai.onnx") || node.OpType != "Constant" ||
            node.Attribute is not [var attribute]) return null;
        return attribute switch
        {
            { Name: "value", T: { } t } => (t.DataType, t.Dims),
            { Name: "value_int", HasI: true } => (7, Array.Empty<long>()),
            { Name: "value_float", HasF: true } => (1, Array.Empty<long>()),
            { Name: "value_ints" } => (7, new long[] { attribute.Ints.Count }),
            { Name: "value_floats" } => (1, new long[] { attribute.Floats.Count }),
            _ => null
        };
    }

    private int Result(NodeProto node, LibrarySchema schema, int slot, Dictionary<string, int>? variables)
    {
        if (node.OpType == "Constant")
            return ConstantInfo(node)?.Type ?? 0;
        if (node.OpType is "Cast" or "BitCast")
            return checked((int)(node.Attribute.FirstOrDefault(a => a.Name == "to")?.I ?? 0));
        if (node.OpType is "QuantizeLinear" or "DequantizeLinear" && node.Input.Count >= 2)
        {
            bool explicitZero = node.Input.Count > 2 && node.Input[2].Length > 0;
            int zero = explicitZero ? Resolve(node.Input[2]) : 0;
            if (explicitZero && zero == 0) return 0;
            return LowPrecision.QuantizationResult(node, Resolve(node.Input[1]), zero);
        }
        if (node.OpType is "Bernoulli" or "RandomUniformLike" or "RandomNormalLike" or "EyeLike" or
            "RandomUniform" or "RandomNormal" or "Multinomial")
        {
            if (node.Attribute.FirstOrDefault(a => a.Name == "dtype") is { } dtype) return checked((int)dtype.I);
            if (node.OpType == "Multinomial") return 6;
            return node.Input.Count == 0 ? 1 : Resolve(node.Input[0]);
        }
        if (Variable(schema.Outputs, slot) is not { } variable) return 0;
        if (variables?.TryGetValue(variable, out int type) == true) return type;
        // A singleton constraint (e.g. bool on a comparison) has a fixed result type.
        if (schema.Types.TryGetValue(variable, out var types) && types is [var only]) variable = only;
        return variable switch
        {
            "tensor(bfloat16)" => (int)ScalarType.BFloat16, "tensor(float16)" => (int)ScalarType.Float16,
            "tensor(float)" => (int)ScalarType.Float32, "tensor(bool)" => (int)ScalarType.Bool,
            "tensor(int64)" => (int)ScalarType.Int64, "tensor(int32)" => (int)ScalarType.Int32, _ => 0
        };
    }
}
