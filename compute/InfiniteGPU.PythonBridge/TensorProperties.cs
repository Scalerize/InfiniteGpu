using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge;

/// <summary>Bind properties and conversions by pinned identity. Only explicit scalar
/// consumers can inspect an element, using the current callback rather than an FX example.</summary>
internal sealed partial class TensorProperties
{
    private readonly Dictionary<nint, LibrarySchema> _functions = [];
    private readonly nint _tensorAffine, _channelAffine, _boolean, _real, _none;
    private readonly nint _integer, _string, _getAttr, _contiguous, _channelsLast, _channelsLast3D;

    internal TensorProperties(Frame f, nint torch, nint aten, nint builtins)
    {
        _integer = f.Attr(builtins, "int");
        _none = f.Attr(builtins, "None");
        _boolean = f.Attr(builtins, "bool");
        _real = f.Attr(builtins, "float");
        _string = f.Attr(builtins, "str");
        _getAttr = f.Attr(builtins, "getattr");
        _contiguous = f.Attr(torch, "contiguous_format");
        _tensorAffine = f.Attr(torch, "per_tensor_affine");
        _channelAffine = f.Attr(torch, "per_channel_affine");
        _channelsLast = f.Attr(torch, "channels_last");
        _channelsLast3D = f.Attr(torch, "channels_last_3d");
        var exists = f.Attr(builtins, "hasattr");
        foreach (var (name, overload) in AtenOperations.PropertySignatures)
        {
            if (Frame.Int64(f.Call(exists, aten, f.String(name))) == 0) continue;
            var packet = f.Attr(aten, name);
            string member = overload.Length == 0 ? "default" : overload;
            if (Frame.Int64(f.Call(exists, packet, f.String(member))) == 0) continue;
            _functions.Add(f.Attr(packet, member), Schema(name, overload));
        }
        foreach (string name in new[] { "size", "stride" })
        {
            var packet = f.Attr(aten, name);
            if (Frame.Int64(f.Call(exists, packet, f.String("Dimname"))) != 0)
                _functions.TryAdd(f.Attr(packet, "Dimname"), Schema(name, "int"));
        }
        foreach (string name in new[] { "numel", "is_complex", "is_floating_point", "is_conj", "is_signed", "equal", "allclose" })
            if (Frame.Int64(f.Call(exists, torch, f.String(name))) != 0)
                _functions.TryAdd(f.Attr(torch, name), Schema(name, ""));
        _functions.Add(f.Attr(builtins, "len"), Schema("len", "Tensor"));
    }

    private static LibrarySchema Schema(string name, string overload) =>
        AtenOperations.Resolve(name, overload) is { } source && AtenOperations.PropertyKind(source) != null
            ? source : throw Unsupported();

    internal LibrarySchema? Identify(Frame f, string kind, nint target, nint args, nint kwargs)
    {
        if (kind == "call_function")
        {
            if (target != _getAttr) return _functions.GetValueOrDefault(target);
            if (Frame.Count(args) != 2 || Frame.Count(kwargs) != 0 || f.Type(f.Item(args, 1)) != _string)
                return null;
            return Frame.Name(f.Item(args, 1)) switch
            {
                "shape" => Schema("size", ""),
                "ndim" => Schema("dim", ""),
                "_version" or "is_leaf" or "output_nr" or "is_distributed" or "retains_grad" => Schema(Frame.Name(f.Item(args, 1)), ""),
                _ => null
            };
        }
        if (kind != "call_method" || f.Type(target) != _string) return null;
        string name = Frame.Name(target);
        return name switch
        {
            "size" or "stride" => Schema(name, Frame.Count(args) + Frame.Count(kwargs) == 1 ? "" : "int"),
            "is_contiguous" => Schema(name, Frame.Count(args) + Frame.Count(kwargs) == 1 ? "" : "memory_format"),
            "ndimension" => Schema("dim", ""),
            "nelement" => Schema("numel", ""),
            "item" or "is_nonzero" or "is_neg" or "is_set_to" or "is_coalesced" => Schema(name, ""),
            "equal" or "allclose" => Schema(name, ""),
            "sparse_dim" or "dense_dim" or "_dimI" or "_dimV" or "_nnz" or "element_size" => Schema(name, ""),
            "dim" or "numel" or "storage_offset" or "is_floating_point" or "is_complex" or
                "get_device" or "is_inference" or "is_pinned" or "_is_zerotensor" or
                "is_conj" or "is_signed" or "is_same_size" or "q_scale" or "q_zero_point" or
                "q_per_channel_axis" or "qscheme" => Schema(name, ""),
            _ => null
        };
    }

    internal nint Evaluate(Frame f, LibrarySchema schema, nint target, nint args, nint kwargs,
        IReadOnlyDictionary<nint, TensorMetadata> layouts, PredicateInputs? predicateInputs = null,
        IReadOnlyDictionary<nint, DimensionNames>? dimensions = null)
    {
        var property = AtenOperations.PropertyKind(schema) ?? throw Unsupported();
        if (TensorPredicates.Handles(property))
            return f.Boolean((predicateInputs ?? throw Unsupported()).Evaluate(f, schema, property, args, kwargs,
                layouts, _real, _integer, _boolean));
        int count = Frame.Count(args);
        int named = Frame.Count(kwargs);
        int arity = schema.Inputs.Length + schema.Attributes.Length;
        if (target == _getAttr) count--;
        if (schema.Name is "sym_is_contiguous" or "is_pinned" or "_choose_qparams_per_tensor" &&
            count + named == 1) arity = 1;
        if (count < 0 || count + named != arity) throw Unsupported();
        nint Argument(int index, string name)
        {
            if (index < count) return f.Item(args, index);
            nint value = PyDict_GetItemString(kwargs, name);
            if (value == 0 && name == "self") value = PyDict_GetItemString(kwargs, "input");
            return value != 0 ? value : throw Unsupported();
        }

        TensorMetadata Input(int index) =>
            layouts.TryGetValue(Argument(schema.Inputs[index].Position, schema.Inputs[index].Name), out var value)
                ? value : throw Unsupported();

        long? axis = null;
        if (TensorPredicates.ProjectsScalars(property))
        {
            if (arity == 2)
            {
                var reduce = Argument(1, "reduce_range");
                if (f.Type(reduce) != _boolean || Frame.Int64(reduce) != 0) throw Unsupported();
            }
            nint source = Argument(0, "self");
            var values = (predicateInputs ?? throw Unsupported()).Project(property, source, Input(0));
            // Read-only tuple in the compiler. An ATen list may feed an indexed
            // access or a shape literal but cannot become mutable graph storage.
            if (values.Parameters is { } p)
                return f.Tuple([f.Own(PyFloat_FromDouble(p.Scale)), f.Integer(p.ZeroPoint)]);
            return f.Tuple([.. values.Vector.Select(i => f.Own(PyLong_FromLongLong(i)))]);
        }
        TensorOrder order = TensorOrder.RowMajor;
        ScalarValue? part = null;
        if (schema.Attributes.Length != 0 && arity == 2)
        {
            var attribute = schema.Attributes[0];
            nint value = Argument(attribute.Position ?? throw Unsupported(), attribute.Name);
            if (schema.Name == "Complex")
            {
                var type = f.Type(value);
                part = attribute.Type switch
                {
                    "bool" when type == _boolean => new ScalarValue(Frame.Int64(value) != 0),
                    "float" when type == _real => new ScalarValue(PyFloat_AsDouble(value)),
                    "int" when type == _integer => new ScalarValue(Frame.Int64(value)),
                    _ => throw Unsupported()
                };
            }
            else if (property == TensorProperty.Pinned)
            {
                if (value != _none) throw Unsupported();
            }
            else if (attribute.Type == "MemoryFormat")
                order = value == _contiguous ? TensorOrder.RowMajor :
                    value == _channelsLast ? TensorOrder.ChannelsLast2D :
                    value == _channelsLast3D ? TensorOrder.ChannelsLast3D : throw Unsupported();
            else if (schema.Name is "size" or "stride" && f.Type(value) == _string)
            {
                if (dimensions == null || !dimensions.TryGetValue(Argument(0, "self"), out var source)) throw Unsupported();
                axis = source.Index(Frame.Name(value));
            }
            else axis = f.Type(value) == _integer ? Frame.Int64(value) : throw Unsupported();
        }
        var result = Input(0).Read(property, axis, order,
            schema.Inputs.Length == 2 ? Input(1) : null, part);
        if (result.Scheme is { } scheme)
        {
            // The dispatcher returns the c10::QScheme ordinal as an IValue integer.
            // Tensor.qscheme() instead returns one of the torch.qscheme singletons.
            if (_functions.ContainsKey(target))
                return f.Integer(scheme == AffineScheme.PerChannel ? 1 : 0);
            return scheme == AffineScheme.PerChannel ? _channelAffine : _tensorAffine;
        }
        return result.IsVector ? f.Tuple([.. result.Vector.Select(i => f.Own(PyLong_FromLongLong(i)))]) :
            ScalarDispatcher.Write(f, result.Scalar);
    }

    private static NotSupportedException Unsupported() =>
        new("Expected a supported tensor property and concrete input metadata.");
}
