using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge;

internal sealed partial class ScalarDispatcher
{
    // PyTorch dtypes are pinned singleton objects. Never call a user conversion hook to guess a dtype.
    private readonly Dictionary<nint, ScalarType> _queryTypes = [];
    private readonly Dictionary<ScalarType, nint> _typeObjects = [];
    private readonly nint _device, _defaultType;

    private void RegisterTypes(Frame f, nint torch)
    {
        foreach (var type in new[] { ScalarType.Bool, ScalarType.UInt8, ScalarType.Int8, ScalarType.Int16,
            ScalarType.Int32, ScalarType.Int64, ScalarType.Float16, ScalarType.BFloat16,
            ScalarType.Float32, ScalarType.Float64, ScalarType.Complex64, ScalarType.Complex128 })
        {
            nint value = f.Attr(torch, type.ToString().ToLowerInvariant());
            _queryTypes.Add(value, type);
            _typeObjects.Add(type, value);
        }
    }

    internal void InspectAttentionMask(Frame f, nint target, nint args, nint kwargs,
        IReadOnlyDictionary<nint, int> parameters, ref TensorInspection[]? requirements)
    {
        if (!_functions.TryGetValue(target, out var schema) ||
            AtenOperations.QueryKindOf(schema) != ModelQuery.AttentionBackend) return;
        nint mask = Frame.Count(args) > 3 ? f.Item(args, 3) : PyDict_GetItemString(kwargs, "attn_mask");
        if (mask == 0 || mask == _none) return;
        if (!parameters.TryGetValue(mask, out int index)) throw Invalid();
        (requirements ??= new TensorInspection[parameters.Count])[index] |=
            TensorInspection.Local | TensorInspection.RequiresGradient;
    }

    internal bool UsesTensorMetadata(nint target) => _functions.TryGetValue(target, out var schema) &&
        schema.Inputs.Length != 0 && (AtenOperations.QueryKindOf(schema) != null || AtenOperations.IsTensorMap(schema) ||
            AtenOperations.IsTensorComparison(schema));

    internal bool SpecializeQuery(nint target) => _functions.TryGetValue(target, out var schema) &&
        (AtenOperations.IsTensorMap(schema) || AtenOperations.IsTensorComparison(schema) ||
            AtenOperations.QueryKindOf(schema) is { } query && (query is ModelQuery.ScalarPair or
                ModelQuery.ScalarTensor or ModelQuery.TensorScalar or ModelQuery.TensorPair ||
                ModelEnvironment.Dependency(query) != EnvironmentRead.None));

    private nint InvokeQuery(Frame f, LibrarySchema schema, ModelQuery operation, nint args, nint kwargs,
        IReadOnlyDictionary<nint, TensorMetadata>? layouts, ModelEnvironment? environment)
    {
        var values = new QueryValue[schema.Inputs.Length + schema.Attributes.Length];
        int positional = Frame.Count(args);
        int named = Frame.Count(kwargs);
        if (positional > values.Length || named > values.Length - positional) throw Invalid();
        foreach (var port in schema.Inputs)
        {
            nint tensor = Argument(port.Position, port.Name);
            if (port.Nullable && (tensor == _none || tensor == 0 && port.Name == "attn_mask" && operation == ModelQuery.AttentionBackend)) continue;
            if (layouts == null || !layouts.TryGetValue(tensor, out var meta) || meta.Quantization != null)
                throw Invalid();
            values[port.Position] = operation == ModelQuery.AttentionBackend ? new QueryValue(meta)
                : new(meta.Specification.Type, meta.Specification.Dimensions.IsEmpty);
        }
        foreach (var attribute in schema.Attributes)
        {
            int position = attribute.Position ?? throw Invalid();
            if (attribute.KeywordOnly && position < positional) throw Invalid();
            nint item = Argument(position, attribute.Name);
            if (item == 0)
            {
                if (operation == ModelQuery.AttentionBackend && attribute.HasDefault)
                {
                    values[position] = attribute.Default switch
                    {
                        "false" => QueryValue.Boolean(false),
                        "0.0" => new QueryValue(new ScalarValue(0d)),
                        "null" => default,
                        _ => throw Invalid()
                    };
                    continue;
                }
                if (attribute is not { HasDefault: true, Default: "null", Nullable: true }) throw Invalid();
                continue;
            }
            if (operation == ModelQuery.CtcListLengths && attribute.List)
            {
                var type = f.Type(item);
                if (type != _tuple && type != _list && type != _immutableList) throw Invalid();
                values[position] = new QueryValue(f.Items(item, 4096).Select(value =>
                    f.Type(value) == _integer ? Frame.Int64(value) : throw Invalid()).ToArray());
                continue;
            }
            values[position] = attribute.Type == "ScalarType" && f.Type(item) == _integer
                ? new QueryValue(TorchTypeIndex.Decode(Frame.Int64(item))) : ReadQuery(f, item);
        }
        if (named != 0) throw Invalid();
        var defaultReal = operation is ModelQuery.ScalarPair or ModelQuery.TensorScalar or ModelQuery.ScalarTensor
            ? DefaultType(f) : ScalarType.Float32;
        var context = environment ?? Capture(f, ModelEnvironment.Dependency(operation));
        var output = ModelQueries.Evaluate(operation, values, defaultReal, context);
        return output.Kind == QueryKind.DataType ? f.Integer(TorchTypeIndex.Encode(output.Operand.Type)) : WriteQuery(f, output);

        nint Argument(int position, string name)
        {
            if (position < positional) return f.Item(args, position);
            nint item = PyDict_GetItemString(kwargs, name);
            if (item != 0) named--;
            return item;
        }
    }

    internal ScalarType DefaultType(Frame f) => TypeOf(f.Call(_defaultType));

    private ScalarType TypeOf(nint item) => _queryTypes.TryGetValue(item, out var type) ? type : throw Invalid();

    internal QueryValue ReadQuery(Frame f, nint item)
    {
        if (item == _none) return default;
        if (_queryTypes.TryGetValue(item, out var type)) return new(type);
        var actual = f.Type(item);
        if (actual == _text) return new(Frame.Name(item));
        if (actual != _device) return new(Read(f, item));
        string name = Frame.Name(f.Attr(item, "type"));
        nint index = f.Attr(item, "index");
        return new(index == _none ? ModelDevice.Parse(name) : ModelDevice.Indexed(name, Frame.Int64(index)));
    }

    internal nint WriteQuery(Frame f, QueryValue value) => value.Kind switch
    {
        QueryKind.None => _none,
        QueryKind.Scalar => Write(f, value.Scalar),
        QueryKind.Text => f.AttributeString(value.Text ?? throw Invalid()),
        QueryKind.Integers => f.Tuple([.. value.Integers.Select(v => f.Integer(checked((int)v)))]),
        QueryKind.Device => f.Call(_device, f.AttributeString(value.Device.ToString())),
        QueryKind.DataType => _typeObjects.TryGetValue(value.Operand.Type, out var dtype) ? dtype : throw Invalid(),
        _ => throw Invalid()
    };
}
