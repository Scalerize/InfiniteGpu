using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class CompressedOracle
{
    internal const int Count = 4;
    private const int Rows = 8, Columns = 12;
    private static readonly (string Name, SparseStorage Layout, int Entries)[] Cases =
        [("sparse_csr", SparseStorage.Csr, 7), ("sparse_csc", SparseStorage.Csc, 0),
            ("sparse_bsr", SparseStorage.Bsr, 5), ("sparse_bsc", SparseStorage.Bsc, 3)];

    internal static void Check(SignatureEvidence log, LibrarySchema schema)
    {
        var descriptor = TensorMetadata.PrivateCompressed(SparseStorage.Bsr, [Rows,Columns], 5, 0,
            [2,3], ScalarType.Int32, 160);
        if (descriptor.ReservedSparseBytes != 160 ||
            descriptor.Read(TensorProperty.StoredEntries).Scalar != new ScalarValue(5L) ||
            descriptor.Read(TensorProperty.DenseAxes).Scalar != new ScalarValue(0L) ||
            !descriptor.Read(TensorProperty.Dimensions).Vector.AsSpan().SequenceEqual([8L,12]))
            throw Invalid();
        log.CompressedAllocation(schema, descriptor);
    }

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var lifetime = new Frame();
        var torch = lifetime.Import("torch");
        var aten = lifetime.Attr(lifetime.Attr(torch, "ops"), "aten");
        var compiler = new FxCompiler(lifetime, torch);
        int calls = 0;
        foreach (var (name, storage, entries) in Cases)
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            bool blocks = storage is SparseStorage.Bsr or SparseStorage.Bsc;
            var options = f.Own(Api.PyDict_New());
            if (Api.PyDict_SetItemString(options, "layout", f.Attr(torch, name)) != 0 ||
                Api.PyDict_SetItemString(options, "dtype", f.Attr(torch, "float32")) != 0) throw Frame.Failed();
            var arguments = f.Tuple([f.Integer(entries), f.Integer(0), f.Tuple([f.Integer(Rows), f.Integer(Columns)]),
                blocks ? f.Tuple([f.Integer(2), f.Integer(3)]) : f.Tuple([]),
                f.Attr(torch, blocks ? "int32" : "int64")]);
            var allocate = f.Attr(f.Attr(aten, "_sparse_compressed_tensor_with_dims"), "default");
            var count = f.Attr(f.Attr(aten, "_nnz"), "default");
            var get = f.Attr(f.Attr(aten, "size"), "int");
            var native = f.Own(Api.PyObject_Call(allocate, arguments, options));
            var current = Frame.Int32(f.Call(count, native));
            var columns = Frame.Int32(f.Call(get, native, f.Integer(1)));
            if (current != entries || columns != Columns) throw Invalid();

            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var operand = f.Invoke(graph, "placeholder", f.String("x"));
            var temporary = f.Invoke(graph, "call_function", allocate, arguments, options);
            var scalar = f.Invoke(graph, "call_function", count, f.Tuple([temporary]));
            var width = f.Invoke(graph, "call_function", get, f.Tuple([temporary, f.Integer(1)]));
            var product = f.Invoke(graph, "call_function", f.Attr(torch, "mul"), f.Tuple([operand, scalar]));
            var result = f.Invoke(graph, "call_function", f.Attr(torch, "add"), f.Tuple([product, width]));
            f.Invoke(graph, "output", result);
            var sample = new FxTensor(FxElementType.Float32, [2],
                MemoryMarshal.AsBytes(new[] { -3f, 4f }.AsSpan()).ToArray());
            // Metadata reads can defer compilation until the sender binds the live arguments.
            var input = codec.Write(sample);
            var inputs = f.Tuple([input]);
            var plan = compiler.TryRead(f, ++calls, module, default, examples: inputs) ??
                compiler.TryRead(f, calls, module, default, live: new FxArguments(f, torch, inputs, compiler.Scalars, default));
            if (plan is not { TensorArguments: [0], Region.InputCount: 1, Region.Steps.Count: 2 }) throw Invalid();
            var actual = executor.Execute(plan.Region, [sample], default).Single();
            var expected = f.Invoke(torch, "add", f.Invoke(torch, "mul", input, f.Integer(current)),
                f.Integer(columns));
            int remaining = 128;
            if (!actual.Data.AsSpan().SequenceEqual(codec.Read(expected, ref remaining).Data)) throw Invalid();
        }
        Console.Error.WriteLine($"PASS {calls} private CSR/CSC/BSR/BSC metadata projections using real ATen allocations. No uninitialized data read.");
    }

    private static InvalidDataException Invalid() => new("Invalid compressed allocation metadata.");
}

