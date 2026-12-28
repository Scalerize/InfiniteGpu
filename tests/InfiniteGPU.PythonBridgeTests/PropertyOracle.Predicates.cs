using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class PropertyOracle
{
    private static void PredicateContract(SignatureEvidence log, LibrarySchema schema, TensorProperty operation)
    {
        bool align = operation == TensorProperty.LeftAligned;
        var left = new TensorMetadata(new(ScalarType.Float32, [2, 3, 1]), [3, 1, 1], 0);
        var right = align ? new TensorMetadata(new(ScalarType.Bool, [2, 3]), [3, 1], 0) : left;
        byte[] source = align ? [] : Vector(1, -2, 0, 7, .125f, -0f);
        byte[] data = align ? [1, 1, 0, 0, 0, 0] : Vector(1, -2, -0f, 7, .125001f, 0);
        var result = TensorPredicates.Evaluate(operation, left, source, right, data, default);
        if (result.Scalar.Boolean != (operation != TensorProperty.AllEqual))
            throw new InvalidDataException("A tensor predicate failed.");
        log.Property(schema, [left, right], result);
    }

    private static byte[] Vector(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    private static void ComparePredicates(Frame f, Tensors codec, nint torch, nint aten, FxCompiler compiler)
    {
        int cases = 0;
        var data = codec.Write(new(FxElementType.Float32, [2, 3, 1], Vector(1, 1, 2, 3, 5, 8)));
        var rounded = codec.Write(new(FxElementType.Float32, [2, 3, 1], Vector(1, 1, 2, 3, 5, 8.00001f)));
        var prefix = codec.Write(new(FxElementType.Bool, [2, 3], [1, 1, 0, 0, 0, 0]));
        var gaps = codec.Write(new(FxElementType.Bool, [2, 3], [1, 0, 1, 0, 0, 0]));
        var empty = f.Own(Api.PyDict_New());
        string Check(string name, nint first, nint second, bool zeroTolerance = false)
        {
            nint op = f.Attr(f.Attr(aten, name), "default");
            nint[] args = zeroTolerance ? [first, second, f.Integer(0), f.Integer(0), f.Boolean(true)] : [first, second];
            var arguments = f.Tuple(args);
            var schema = compiler.Properties.Identify(f, "call_function", op, arguments, empty) ??
                throw new InvalidDataException("Missing predicate identity.");
            var live = new FxArguments(f, torch, f.Tuple([first, second]), compiler.Scalars, default,
                [name == "_nested_tensor_from_mask_left_aligned" ? TensorInspection.None : TensorInspection.Predicate,
                 TensorInspection.Predicate]);
            var payloads = new PredicateInputs(default);
            foreach (var (index, bytes) in live.Predicates!) payloads.Add(args[index], bytes);
            if (name == "_nested_tensor_from_mask_left_aligned" && live.Predicates!.Count != 1)
                throw new InvalidDataException("An alignment test read the data tensor.");
            var layouts = new Dictionary<nint, TensorMetadata> { [first] = live.Metadata[0]!, [second] = live.Metadata[1]! };
            var actual = compiler.Properties.Evaluate(f, schema, op, arguments, empty, layouts, payloads);
            if (Frame.Int64(actual) != Frame.Int64(f.Call(op, args)))
                throw new InvalidDataException("Unexpected tensor predicate " + name);
            cases++;
            return live.Signature;
        }
        Check("equal", data, rounded);
        Check("equal", prefix, gaps);
        Check("allclose", data, rounded);
        Check("allclose", data, rounded, zeroTolerance: true);
        if (Check("_nested_tensor_from_mask_left_aligned", data, prefix) ==
            Check("_nested_tensor_from_mask_left_aligned", data, gaps))
            throw new InvalidDataException("Distinct prefix masks shared one FX descriptor.");
        Console.Error.WriteLine($"PASS {cases} PyTorch predicate comparisons including equal strides with different mask contents.");
    }
}
