using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using static InfiniteGPU.PythonBridge.CPython.Api;
using static InfiniteGPU.PythonBridge.CPython.Frame;
using Pair = InfiniteGPU.PythonBridge.FxForwardDual.Pair;

namespace InfiniteGPU.PythonBridge;

internal sealed partial class FxCompiler
{
    private readonly Dictionary<nint, LibrarySchema> _dualOperators = [];
    private readonly Dictionary<nint, FxOp> _dualArithmetic = [];

    private void RegisterDuals(Frame f, nint aten, nint builtins)
    {
        nint exists = f.Attr(builtins, "hasattr");
        foreach (var (name, overload) in AtenOperations.DualSignatures)
        {
            if (Int64(f.Call(exists, aten, f.String(name))) != 1) continue;
            var packet = f.Attr(aten, name);
            string member = overload.Length == 0 ? "default" : overload;
            if (Int64(f.Call(exists, packet, f.String(member))) != 1) continue;
            _dualOperators.Add(f.Attr(packet, member), AtenOperations.Resolve(name, overload) ?? throw Unsupported());
        }
        foreach (var (name, operation) in Methods)
        {
            if (operation is not (FxOp.Add or FxOp.Subtract or FxOp.Multiply or FxOp.MatMul or
                FxOp.Neg or FxOp.Log or FxOp.Exp or FxOp.Sin or FxOp.Cos or FxOp.Square)) continue;
            var packet = f.Attr(aten, name);
            string member = operation is FxOp.Add or FxOp.Subtract or FxOp.Multiply ? "Tensor" : "default";
            if (Int64(f.Call(exists, packet, f.String(member))) == 1) _dualArithmetic[f.Attr(packet, member)] = operation;
        }
    }

    private Pair CompilePair(Frame f, LibrarySchema schema, nint args, nint kwargs,
        IReadOnlyDictionary<nint, int> slots, IReadOnlyDictionary<nint, TensorMetadata> layouts,
        IReadOnlyDictionary<nint, Pair> pairs, FxForwardDual graph)
    {
        var op = AtenOperations.DualKind(schema) ?? throw Unsupported();
        bool create = op is DualTransform.Create or DualTransform.CopyPair;
        int n = create ? 2 : 1;
        if (Count(args) != n + 1 || Count(kwargs) != (schema.WritesState ? 1 : 0)) throw Unsupported();
        nint value = f.Item(args, 0), level = f.Item(args, n);
        if (f.Type(level) != _integer) throw Unsupported();

        Pair pair;
        if (create)
        {
            nint tangent = f.Item(args, 1);
            if (!slots.TryGetValue(value, out int x) || !slots.TryGetValue(tangent, out int dx) ||
                !layouts.TryGetValue(value, out var a) || !layouts.TryGetValue(tangent, out var b) ||
                a.IsCoo || b.IsCoo || a.Conjugated || b.Conjugated || a.Quantization != null || b.Quantization != null)
                throw Unsupported();
            FxForwardDual.CheckInputs(a.Specification, b.Specification);
            pair = new(x, dx);
        }
        else if (!pairs.TryGetValue(value, out pair)) throw Unsupported();
        int? destination = null;
        if (schema.WritesState)
        {
            nint output = PyDict_GetItemString(kwargs, "out");
            if (output == 0 || !slots.TryGetValue(output, out int slot) || Count(f.Attr(output, "users")) != 1)
                throw Unsupported();
            destination = slot;
        }
        return graph.Project(schema, pair, Int64(level), destination);
    }
}
