using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class PoolGradientOracle
{
    internal const int ReplayCount = 2;
    internal const int Count = 8 + ReplayCount;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model, bool replayOnly = false) =>
        TensorOracle.Run(runtime, model, "indexed max-pool gradients", replayOnly ? ReplayCount : Count,
            schema => !schema.WritesState && AtenOperations.Kind(schema) == OperationKind.IndexedMaxPoolGradient &&
                // FractionFixture provides the fractional windows. BlockedAdjointFixture
                // supplies the matching oneDNN producer and layout for its gradients.
                !TupleWriteOracle.IsFraction(schema) && !AtenOperations.IsBlockedLayout(schema.Name) &&
                (!replayOnly || schema.Name == "max_pool2d_backward"), Cases);

    // The short ATen spelling is dispatched only on MPS at 2.10. Preserve the
    // exact source schema in FX and construct a reference on PyTorch CPU.
    internal static nint RecomputedReference(Frame frame, nint aten, nint[] tensors, AtenArguments options)
    {
        nint Pair(string key) => frame.Tuple([.. options.Values.OfType<AtenIntegers>().Single(x => x.Name == key)
            .Values.Select(value => frame.Integer(checked((int)value)))]);
        var k = Pair("kernel_size");
        var s = Pair("stride");
        var p = Pair("padding");
        var d = Pair("dilation");
        var ceil = frame.Boolean(options.Values.OfType<AtenFlag>().Single(x => x.Name == "ceil_mode").Value);
        var forward = frame.Invoke(frame.Attr(aten, "max_pool2d_with_indices"), "default", tensors[1], k, s, p, d, ceil);
        var result = frame.Invoke(frame.Attr(aten, "max_pool2d_with_indices_backward"), "default",
            tensors[0], tensors[1], k, s, p, d, ceil, frame.Item(forward, 1));
        Console.Error.WriteLine("MPS-only max_pool2d_backward compared with PyTorch CPU forward indices and indexed backward.");
        return tensors.Length == 2 ? result : frame.Invoke(tensors[2], "copy_", result);
    }

    internal static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        bool adaptive = schema.Name.StartsWith("adaptive_", StringComparison.Ordinal);
        int rank = schema.Name.Contains("2d", StringComparison.Ordinal) ? 2 : 3;
        foreach (bool unbatched in new[] { false, true })
        {
            int[] prefix = unbatched ? [2] : [1, 2];
            int[] source = [.. prefix, .. Enumerable.Repeat(1, rank - 1), 5];
            int[] target = [.. prefix, .. Enumerable.Repeat(1, rank - 1), 2];
            var self = Float(source, 1, 2, 9, 3, 5, 6, 2, 1, 4, 8);
            var incoming = Float(target, -2, 5, 7, -1);
            long[] indices = [2, 2, 0, 4];
            var positions = new FxTensor(FxElementType.Int64, target, MemoryMarshal.AsBytes(indices.AsSpan()).ToArray());
            AtenArguments args = adaptive ? new() :
                new(Spatial("kernel_size", 3), Spatial("stride", 2),
                    new AtenIntegers("padding", new long[rank]), Spatial("dilation", 1), new AtenFlag("ceil_mode", false));
            FxTensor[] operands = schema.Name == "max_pool2d_backward" ? [incoming, self] : [incoming, self, positions];
            yield return new(operands, args, [0, 0, 3, 0, 0, 7, 0, 0, 0, -1], source);
        }

        AtenIntegers Spatial(string name, long last) => new(name, [.. Enumerable.Repeat(1L, rank - 1), last]);
        static FxTensor Float(int[] shape, params float[] values) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    }
}
