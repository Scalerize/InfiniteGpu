using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class PropertyOracle
{
    private static void CheckAxis(SignatureEvidence log, LibrarySchema schema)
    {
        static LibrarySchema Find(string name) =>
            AtenOperations.Resolve(name, "") ?? throw new InvalidDataException("Unregistered jagged protocol.");
        TensorSpec flat = new(ScalarType.Float32, [3, 2]);
        TensorSpec offsets = new(ScalarType.Int64, [3]);
        var dummy = AtenOperations.BindBatch(Find("_nested_get_jagged_dummy"), null, [offsets], new());
        var view = Find("_nested_view_from_jagged");
        var bound = AtenOperations.BindBatch(view, (RaggedBatch)dummy.Operation, [flat, offsets, dummy.Result], new());
        if (schema.Name != "_nested_get_ragged_idx")
        {
            var result = AtenOperations.JaggedCacheShape(schema, view, new(), 1, 2);
            long expected = schema.Name == "_nested_get_min_seqlen" ? 1 : 2;
            if (result.Vector is not [var length, 0] || length != expected)
                throw new InvalidDataException("A jagged descriptor lost its zero-sized cache.");
            try { _ = AtenOperations.JaggedCacheShape(schema, view, new(), 2, 1); }
            catch (NotSupportedException)
            {
                log.Property(schema, [new(flat, [2, 1], 0), new(offsets, [1], 0)], result);
                return;
            }
            throw new InvalidDataException("Inverted jagged cache bounds accepted.");
        }
        int axis = AtenOperations.JaggedAxis(view, new());
        if (bound.Operation is not RaggedBatch { AssemblesJagged: true } || axis != 1 ||
            AtenOperations.JaggedAxis(Find("_nested_view_from_jagged_copy"), new(new AtenInteger("ragged_idx", 1))) != axis ||
            AtenOperations.JaggedAxis(Find("_nested_from_padded_tensor"), new(new AtenInteger("sum_S", 3))) != axis)
            throw new InvalidDataException("Invalid logical axis for this nested constructor.");
        Reject(view, new(new AtenInteger("ragged_idx", 0)));
        Reject(view, new(new AtenInteger("ragged_idx", 2)));
        Reject(Find("_nested_get_jagged_dummy"), new());
        Reject(Find("_nested_get_values"), new());
        Reject(Find("clone"), new());
        Reject(view with { }, new());
        log.Property(schema, [new(flat, [2, 1], 0), new(offsets, [1], 0)], new((long)axis));

        static void Reject(LibrarySchema producer, AtenArguments args)
        {
            try { _ = AtenOperations.JaggedAxis(producer, args); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("Unproved jagged provenance accepted.");
        }
    }

    internal static void Axis(string runtime, string model, bool cached = false)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var f = new Frame();
        var torch = f.Import("torch");
        var aten = f.Attr(f.Attr(torch, "ops"), "aten");
        var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        var module = f.Invoke(f.Import("types"), "SimpleNamespace");
        Frame.Set(module, "graph", graph);
        nint Op(string name) => f.Attr(f.Attr(aten, name), "default");
        nint Node(nint target, params nint[] args) => f.Invoke(graph, "call_function", target, f.Tuple(args));
        var input = f.Invoke(graph, "placeholder", f.String("input"));
        var offsets = f.Invoke(graph, "placeholder", f.String("offsets"));
        var handle = Node(Op("_nested_get_jagged_dummy"), offsets);
        nint Cache(int n) => Node(Op("zeros"), f.Tuple([f.Integer(n), f.Integer(0)]));
        var none = f.Attr(f.Import("builtins"), "None");
        var nested = cached ? Node(Op("_nested_view_from_jagged"), input, offsets, handle, none,
            f.Integer(1), Cache(1), Cache(2)) : Node(Op("_nested_view_from_jagged"), input, offsets, handle);
        var size = f.Attr(f.Attr(aten, "size"), "int");
        nint Length(string name) => Node(size, Node(Op(name), nested), f.Integer(0));
        var axis = cached ? Length("_nested_get_min_seqlen") : Node(Op("_nested_get_ragged_idx"), nested);
        var maximum = cached ? Length("_nested_get_max_seqlen") : 0;
        var values = Node(Op("_nested_get_values_copy"), nested);
        var add = f.Attr(torch, "add");
        var increment = Node(add, values, axis);
        f.Invoke(graph, "output", f.Tuple([cached ? Node(add, increment, maximum) : increment]));
        var region = new FxCompiler(f, torch).Read(f, 0, module).Region;

        float[] data = [1, -3, 9, 0, -6.5f, .25f];
        long[] indices = [0, 1, 3];
        var flat = new FxTensor(FxElementType.Float32, [3, 2], MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
        var index = new FxTensor(FxElementType.Int64, [3], MemoryMarshal.AsBytes(indices.AsSpan()).ToArray());
        var codec = new Tensors(f, torch);
        var builder = f.Attr(f.Attr(torch, "nested"), "nested_tensor_from_jagged");
        var reference = cached ? f.Call(builder, codec.Write(flat), codec.Write(index), none, f.Integer(1), f.Integer(1), f.Integer(2))
            : f.Call(builder, codec.Write(flat), codec.Write(index));
        if (cached)
        {
            var minimumCache = f.Call(Op("_nested_get_min_seqlen"), reference);
            var maximumCache = f.Call(Op("_nested_get_max_seqlen"), reference);
            var minimumSize = f.Call(size, minimumCache, f.Integer(0));
            var maximumSize = f.Call(size, maximumCache, f.Integer(0));
            var nativeResult = f.Call(add, f.Call(add, f.Invoke(reference, "values"), minimumSize), maximumSize);
            int limit = 1024;
            var native = codec.Read(nativeResult, ref limit);
            var result = executor.Execute(region, [flat, index], default).Single();
            if (Frame.Int64(minimumSize) != 1 || Frame.Int64(maximumSize) != 2 ||
                !native.Shape.AsSpan().SequenceEqual(result.Shape) || !native.Data.AsSpan().SequenceEqual(result.Data))
                throw new InvalidDataException("Inconsistent jagged min/max metadata.");
            Console.Error.WriteLine("PASS 2 private jagged cache descriptors and numeric projection against PyTorch.");
            return;
        }
        var expectedAxis = f.Call(Op("_nested_get_ragged_idx"), reference);
        int budget = 1024;
        var expected = codec.Read(f.Invoke(torch, "add", f.Invoke(reference, "values"), expectedAxis), ref budget);
        var output = executor.Execute(region, [flat, index], default).Single();
        if (Frame.Int64(expectedAxis) != 1 || output.Type != expected.Type ||
            !output.Shape.AsSpan().SequenceEqual(expected.Shape) || !output.Data.AsSpan().SequenceEqual(expected.Data))
            throw new InvalidDataException("Inconsistent jagged axis at the numeric consumer.");
        Console.Error.WriteLine("PASS jagged axis and numeric consumer against PyTorch nested_tensor_from_jagged.");
    }
}
