using InfiniteGPU.Compute.Operators;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge;

/// <summary>Invocation-local bytes for data-dependent branches. Charge every
/// evaluation, including repeated uses of one tensor in a single program.</summary>
internal sealed class PredicateInputs(CancellationToken token)
{
    private readonly Dictionary<nint, byte[]> _data = [];
    private int _remaining = TensorPredicates.MaximumExaminedBytes;

    internal void Add(nint parameter, byte[] data) => _data.Add(parameter, data);

    internal TensorPropertyValue Project(TensorProperty property, nint source, TensorMetadata layout) =>
        TensorPredicates.Project(property, layout, Bytes(source), token);

    internal bool Evaluate(Frame f, LibrarySchema schema, TensorProperty property, nint args, nint kwargs,
        IReadOnlyDictionary<nint, TensorMetadata> layouts, nint real, nint integer, nint boolean)
    {
        int count = Frame.Count(args);
        int named = Frame.Count(kwargs);
        int consumed = 0;
        if (count + named > 2 + schema.Attributes.Length || count + named < 2) throw Invalid();
        nint Argument(int index, string name)
        {
            if (index < count) return f.Item(args, index);
            nint value = PyDict_GetItemString(kwargs, name);
            if (value == 0 && name == "self") value = PyDict_GetItemString(kwargs, "input");
            if (value != 0) consumed++;
            return value;
        }

        nint first = Argument(0, schema.Inputs[0].Name);
        nint second = Argument(1, schema.Inputs[1].Name);
        if (!layouts.TryGetValue(first, out var a) || !layouts.TryGetValue(second, out var b)) throw Invalid();
        byte[] left = property == TensorProperty.LeftAligned ? [] : Bytes(first);
        var right = Bytes(second);
        SpecialArithmetic? settings = null;
        if (property == TensorProperty.AllClose)
        {
            float relative = Tolerance(Argument(2, "rtol"), 1e-5f);
            float absolute = Tolerance(Argument(3, "atol"), 1e-8f);
            nint nan = Argument(4, "equal_nan");
            if (nan != 0 && f.Type(nan) != boolean) throw Invalid();
            settings = new(OperationKind.IsClose, relativeTolerance: relative, absoluteTolerance: absolute,
                equalNaN: nan != 0 && Frame.Int64(nan) != 0);
        }
        if (named != consumed) throw Invalid();
        return TensorPredicates.Evaluate(property, a, left, b, right, token, settings).Scalar.Boolean;

        float Tolerance(nint value, float fallback)
        {
            if (value == 0) return fallback;
            nint type = f.Type(value);
            double result = type == real ? PyFloat_AsDouble(value) : type == integer ? Frame.Int64(value) : throw Invalid();
            if (!(result >= 0 && result <= float.MaxValue)) throw Invalid();
            return (float)result;
        }
    }

    internal byte[] Bytes(nint key)
    {
        if (!_data.TryGetValue(key, out var bytes) || bytes.Length > _remaining) throw Invalid();
        _remaining -= bytes.Length;
        return bytes;
    }

    private static NotSupportedException Invalid() =>
        new("Expected a bounded tensor predicate and supported literal settings.");
}
