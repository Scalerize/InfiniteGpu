using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge;

/// <summary>Bind only the exact, preloaded ATen scalar overloads. A tensor or
/// a symbolic Python object can never be converted into a scalar by this path.</summary>
internal sealed partial class ScalarDispatcher
{
    private readonly Dictionary<nint, LibrarySchema> _functions = [];
    private readonly Dictionary<nint, LibrarySchema> _integerOperators = [];
    private readonly nint _integer, _real, _boolean, _complex;

    internal ScalarDispatcher(Frame frame, nint torch, nint aten, nint builtins)
    {
        _torch = torch;
        _integer = frame.Attr(builtins, "int");
        _real = frame.Attr(builtins, "float");
        _boolean = frame.Attr(builtins, "bool");
        _complex = frame.Attr(builtins, "complex");
        _text = frame.Attr(builtins, "str");
        _tuple = frame.Attr(builtins, "tuple");
        _list = frame.Attr(builtins, "list");
        _immutableList = frame.Attr(frame.Import("torch.fx.immutable_collections"), "immutable_list");
        _none = frame.Attr(builtins, "None");
        _map = frame.Attr(builtins, "dict");
        _immutableMap = frame.Attr(frame.Import("torch.fx.immutable_collections"), "immutable_dict");
        _device = frame.Attr(torch, "device");
        _defaultType = frame.Attr(torch, "get_default_dtype");
        RegisterTypes(frame, torch);
        _integerOperators.Add(_text, AtenOperations.Resolve("str", "") ?? throw Invalid());
        foreach (var name in new[] { "bin", "oct", "hex" })
            _integerOperators.Add(frame.Attr(builtins, name), AtenOperations.Resolve(name, "") ?? throw Invalid());
        var exists = frame.Attr(builtins, "hasattr");
        var operators = frame.Import("operator");
        _operatorEqual = frame.Attr(operators, "eq");
        _operatorDifferent = frame.Attr(operators, "ne");
        _enumType = frame.Attr(frame.Import("enum"), "EnumType");
        _baseEqual = frame.Attr(frame.Attr(builtins, "object"), "__eq__");
        _baseDifferent = frame.Attr(frame.Attr(builtins, "object"), "__ne__");
        _futureClass = frame.Attr(frame.Attr(torch, "futures"), "Future");
        _futureBase = frame.Attr(frame.Attr(torch, "_C"), "Future");
        _futureDone = frame.Attr(_futureBase, "done");
        _futureValue = frame.Attr(_futureBase, "value");
        _wait = frame.Attr(frame.Attr(torch, "jit"), "wait");
        RegisterDiagnostics(frame, aten, builtins, exists);
        foreach (var name in new[] { "add", "sub", "mul", "floordiv", "mod", "neg", "eq", "ne", "gt", "ge", "lt", "le" })
        {
            var schema = AtenOperations.Resolve(name == "mod" ? "remainder" : name, "int");
            if (schema != null && AtenOperations.ScalarKind(schema) != null)
                _integerOperators.Add(frame.Attr(operators, name), schema);
        }
        foreach (var group in AtenOperations.ScalarSignatures.Concat(AtenOperations.TextSignatures).Concat(
                     AtenOperations.CollectionSignatures).Concat(AtenOperations.QuerySignatures).GroupBy(pair => pair.Name))
        {
            if (Frame.Int64(frame.Call(exists, aten, frame.String(group.Key))) == 0) continue;
            var packet = frame.Attr(aten, group.Key);
            foreach (var (name, overload) in group)
            {
                var attribute = overload.Length == 0 ? "default" : overload;
                if (Frame.Int64(frame.Call(exists, packet, frame.String(attribute))) == 0) continue;
                var function = frame.Attr(packet, attribute);
                var schema = AtenOperations.Resolve(name, overload) ?? throw Invalid();
                _functions.Add(function, schema);
            }
        }
    }

    internal bool TryCall(Frame frame, nint target, nint args, nint kwargs, out nint value,
        HashSet<nint>? owned = null, IReadOnlyDictionary<nint, TensorMetadata>? layouts = null,
        ModelEnvironment? environment = null, TensorIdentities? identities = null)
    {
        value = 0;
        if (!_functions.TryGetValue(target, out var schema))
        {
            if (target == _wait || (target == _operatorEqual || target == _operatorDifferent) &&
                Frame.Count(args) == 2 && frame.Type(frame.Type(frame.Item(args, 0))) == _enumType)
            {
                var special = target == _wait ? ModelQuery.CompletedFuture :
                    target == _operatorEqual ? ModelQuery.EnumEqual : ModelQuery.EnumNotEqual;
                value = LocalValue(frame, special, args, kwargs);
                return true;
            }
            if (!_integerOperators.TryGetValue(target, out schema) || Frame.Count(kwargs) != 0 ||
                Frame.Count(args) != schema.Attributes.Length) return false;
            for (int i = 0; i < schema.Attributes.Length; ++i)
                if (frame.Type(frame.Item(args, i)) != _integer) return false;
        }
        if (AtenOperations.QueryKindOf(schema) is { } query)
        {
            value = query is ModelQuery.CompletedFuture or ModelQuery.EnumEqual or ModelQuery.EnumNotEqual
                ? LocalValue(frame, query, args, kwargs)
                : InvokeQuery(frame, schema, query, args, kwargs, layouts, environment);
            return true;
        }
        if (AtenOperations.TextKind(schema) != null)
        {
            value = InvokeText(frame, schema, args, kwargs);
            if (frame.Type(value) == _list) owned?.Add(value);
            return true;
        }
        if (AtenOperations.CollectionOperation(schema) != null)
        {
            value = InvokeCollection(frame, schema, args, kwargs, owned, identities);
            return true;
        }
        int positional = Frame.Count(args);
        if (positional > schema.Attributes.Length || Frame.Count(kwargs) != schema.Attributes.Length - positional)
            throw Invalid();
        Span<ScalarValue> inputs = stackalloc ScalarValue[schema.Attributes.Length];
        for (int i = 0; i < inputs.Length; ++i)
        {
            nint source = i < positional ? frame.Item(args, i) : PyDict_GetItemString(kwargs, schema.Attributes[i].Name);
            if (source == 0) throw Invalid();
            inputs[i] = Read(frame, source);
        }
        var operation = AtenOperations.BindScalar(schema, inputs);
        var result = ScalarMath.Evaluate(operation, inputs);
        var first = Write(frame, ReturnValue(operation.Function, result.First));
        value = result.Second is { } second ? frame.Tuple([first, Write(frame, second)]) : first;
        return true;
    }

    internal static ScalarValue ReturnValue(ScalarFunction function, ScalarValue value)
    {
        if (function != ScalarFunction.IntegerPower) return value;
        // The pinned torch.ops overload boxes a Python float despite its integral schema.
        // Keep integer arithmetic in the common engine and refuse a lossy boundary conversion.
        double number = value.Integer;
        if (checked((Int128)number) != value.Integer) throw Invalid();
        return new(number);
    }

    internal ScalarValue Read(Frame frame, nint value)
    {
        var type = frame.Type(value);
        if (type == _integer) return new(Frame.Int64(value));
        if (type == _boolean) return new(Frame.Int64(value) != 0);
        if (type == _real) return new(PyFloat_AsDouble(value));
        if (type == _complex)
            return new(new System.Numerics.Complex(PyComplex_RealAsDouble(value), PyComplex_ImagAsDouble(value)));
        throw Invalid();
    }

    internal static nint Write(Frame frame, ScalarValue value) => value.Type switch
    {
        ScalarType.Int64 => frame.Own(PyLong_FromLongLong(value.Integer)),
        ScalarType.Bool => frame.Boolean(value.Boolean),
        ScalarType.Float64 => frame.Own(PyFloat_FromDouble(value.Real)),
        ScalarType.Complex128 => frame.Own(PyComplex_FromDoubles(value.Number.Real, value.Number.Imaginary)),
        _ => throw Invalid()
    };

    private static NotSupportedException Invalid() =>
        new("Expected an exact scalar overload and primitive scalar arguments.");
}
