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
    private static void ScalarProjection(SignatureEvidence log, LibrarySchema schema, TensorProperty operation)
    {
        bool list = operation == TensorProperty.IntegerList;
        var source = new TensorMetadata(new(list ? ScalarType.Int32 : ScalarType.Float32, [4]), [1], 0);
        ReadOnlySpan<int> integers = [int.MinValue, 0, 3, int.MaxValue];
        ReadOnlySpan<float> range = [-2f, -.25f, 4f, 253f];
        var result = TensorPredicates.Project(operation, source,
            list ? MemoryMarshal.AsBytes(integers) : MemoryMarshal.AsBytes(range), default);
        if (list ? !result.Vector.AsSpan().SequenceEqual([int.MinValue, 0L, 3L, int.MaxValue])
            : result.Parameters is not { Scale: 1, ZeroPoint: 2, Signed: false })
            throw new InvalidDataException(schema.Signature);
        log.Property(schema, [source], result);
    }

    internal static void Projections(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var f = new Frame();
        var torch = f.Import("torch");
        var aten = f.Attr(f.Attr(torch, "ops"), "aten");
        var get = f.Attr(f.Import("operator"), "getitem");
        var codec = new Tensors(f, torch);
        var schemaSet = Schemas().Where(s => s.Name is "_tensor_to_list" or "_choose_qparams_per_tensor").ToArray();
        if (schemaSet.Length != 2) throw new InvalidDataException("Missing scalar projection.");
        int calls = 0;
        foreach (var schema in schemaSet)
        {
            bool list = schema.Name == "_tensor_to_list";
            var op = f.Attr(f.Attr(aten, schema.Name), "default");
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var x = f.Invoke(graph, "placeholder", f.String("x"));
            var subject = f.Invoke(graph, "placeholder", f.String("subject"));
            nint Node(nint fn, params nint[] args) => f.Invoke(graph, "call_function", fn, f.Tuple(args));
            var projection = Node(op, subject);
            var first = Node(get, projection, f.Integer(0));
            var second = Node(get, projection, f.Integer(-1));
            f.Invoke(graph, "output", Node(f.Attr(torch, "add"), Node(f.Attr(torch, "mul"), x, first), second));
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var input = new FxTensor(FxElementType.Float32, [1], BitConverter.GetBytes(2f));
            var value = codec.Write(input);
            nint? key = null;
            FxPlan? firstPlan = null;
            for (int iteration = 0; iteration < 3; iteration++)
            {
                bool odd = iteration == 1;
                int[] ints = odd ? [7, 0, -1] : [-4, 1, 3];
                float[] floats = odd ? [-4, 3, 506] : [-2, 0, 253];
                var tensor = codec.Write(list
                    ? new(FxElementType.Int32, [3], MemoryMarshal.AsBytes(ints.AsSpan()).ToArray())
                    : new(FxElementType.Float32, [3], MemoryMarshal.AsBytes(floats.AsSpan()).ToArray()));
                var expected = f.Call(op, tensor);
                var actualArgs = f.Tuple([value, tensor]);
                key ??= session.BindPlan(f, module, actualArgs);
                var plan = session.ResolvePlan(f, actualArgs, key.Value);
                firstPlan ??= plan;
                if (ReferenceEquals(plan, firstPlan) == odd || !plan.TensorArguments.AsSpan().SequenceEqual([0]))
                    throw new InvalidDataException("A scalar projection reused the wrong invocation or leaked its source.");
                var result = executor.Execute(plan.Region, [input], default).Single();
                var reference = f.Invoke(f.Invoke(value, "mul", f.Item(expected, 0)), "add", f.Item(expected, Frame.Count(expected) - 1));
                int budget = 32;
                if (!result.Data.AsSpan().SequenceEqual(codec.Read(reference, ref budget).Data))
                    throw new InvalidDataException(schema.Signature);
                calls++;
            }
        }
        Console.Error.WriteLine($"PASS 2 local scalar projections, {calls} PyTorch comparisons and value-sensitive cache checks.");
    }
}
