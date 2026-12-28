using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class PropertyOracle
{
    private static (FxTensor[] Inputs, AtenArguments Settings) Example(TensorProperty property, bool malformed)
    {
        static FxTensor I(int[] shape, params long[] indices) =>
            new(FxElementType.Int64, shape, MemoryMarshal.AsBytes(indices.AsSpan()).ToArray());
        var values = new FxTensor(FxElementType.Float32, [3], new byte[12]);
        if (property == TensorProperty.CheckLinearStatus)
        {
            int[] info = [0, malformed ? 1 : 0];
            return ([new(FxElementType.Int32, [2], MemoryMarshal.AsBytes(info.AsSpan()).ToArray())],
                new(new AtenText("api_name", "linalg.inv"), new AtenFlag("is_matrix", false)));
        }
        if (property == TensorProperty.CheckCoordinates)
            return ([I([2, 3], 0, 0, 1, 0, malformed ? 0 : 1, 2), values],
                new(new AtenIntegers("size", [2, 3]), new AtenFlag("is_coalesced", true)));

        var offsets = I([3], 0, 2, 3);
        var minors = I([3], 0, malformed ? 3 : 2, 1);
        if (property == TensorProperty.CheckCompressedIndices)
            return ([offsets, minors], new(new AtenFlag("is_crow", true), new AtenInteger("cdim", 2),
                new AtenInteger("dim", 3), new AtenInteger("nnz", 3)));

        bool cols = property is TensorProperty.CheckColumns or TensorProperty.CheckBlockColumns;
        bool blocks = property is TensorProperty.CheckBlockColumns or TensorProperty.CheckBlockRows;
        if (blocks) values = new(FxElementType.Float32, [3, 2, 2], new byte[48]);
        long major = blocks ? 4 : 2, minor = blocks ? 6 : 3;
        var size = new AtenIntegers("size", cols ? [minor, major] : [major, minor]);
        return ([offsets, minors, values], property == TensorProperty.CheckCompressedMatrix
            ? new(size, new AtenText("layout", "sparse_csr")) : new(size));
    }

    private static void CheckAssertion(SignatureEvidence log, LibrarySchema schema, TensorProperty property)
    {
        TensorMetadata Metadata(FxTensor x, int port)
        {
            long[] stride = new long[x.Shape.Length];
            long size = 1;
            for (int i = stride.Length - 1; i >= 0; --i)
            {
                stride[i] = size;
                size *= x.Shape[i];
            }
            bool scalar = port == 0 && property is TensorProperty.AssertAsync or TensorProperty.AssertWithDependency;
            return new(x.Specification(), stride, 0, false, null, false, scalar ? x.Data : default);
        }

        void Check(bool invalid, CancellationToken token)
        {
            var (input, settings) = property >= TensorProperty.AssertAsync
                ? Condition(schema, property, invalid) : Example(property, invalid);
            var layouts = input.Select(Metadata).ToArray();
            ReadOnlyMemory<byte>[] bytes = [.. schema.Inputs.Select((p, i) => (p, i))
                .Where(x => TensorAssertions.NeedsData(property, x.p.Name))
                .Select(x => (ReadOnlyMemory<byte>)input[x.i].Data)];
            AtenOperations.ValidateTensors(schema, settings, layouts, bytes, token);
            if (invalid) return;
            byte[]? dependency = null;
            if (TensorAssertions.ReturnsDependency(property))
            {
                var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
                var program = new FxRegion(0, 1, [new(FxOp.Aten, 0, Call: new("clone", "", [0], new()))], [1]);
                var result = new FxRegionExecutor(runtime, default, 4096).Execute(program, [input[^1]], default).Single();
                if (result.Type != input[^1].Type || !result.Shape.AsSpan().SequenceEqual(input[^1].Shape) ||
                    !result.Data.AsSpan().SequenceEqual(input[^1].Data) || ReferenceEquals(result.Data, input[^1].Data))
                    throw new InvalidDataException("A validation dependency changed or escaped its copy.");
                dependency = result.Data;
            }
            log.Assertion(schema, layouts, property < TensorProperty.AssertAsync ? bytes :
                [.. input.Select(x => (ReadOnlyMemory<byte>)x.Data)], dependency);
        }
        try { Check(true, default); throw new InvalidOperationException("Malformed indices or a failed routine accepted."); }
        catch (InvalidDataException) { }
        try { Check(false, new(true)); throw new InvalidDataException("Cancellation ignored."); }
        catch (OperationCanceledException) { }
        Check(false, default);
    }

    internal static void Assertions(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var f = new Frame();
        var torch = f.Import("torch");
        var aten = f.Attr(f.Attr(torch, "ops"), "aten");
        var builtins = f.Import("builtins");
        var codec = new Tensors(f, torch);
        int checks = 0;
        foreach (var schema in Schemas())
        {
            if (AtenOperations.PropertyKind(schema) is not { } property || !TensorAssertions.Handles(property) ||
                property >= TensorProperty.AssertAsync) continue;
            var (input, settings) = Example(property, false);
            var op = f.Attr(f.Attr(aten, schema.Name), "default");
            var arguments = f.Own(Api.PyDict_New());
            foreach (var argument in settings.Values)
            {
                nint value = argument switch
                {
                    AtenText text when text.Name == "layout" => f.Attr(torch, text.Value),
                    AtenText text => f.String(text.Value),
                    AtenFlag flag => f.Boolean(flag.Value),
                    AtenInteger i => f.Integer((int)i.Value),
                    AtenIntegers shape => f.Tuple([.. shape.Values.Select(x => f.Integer((int)x))]),
                    _ => throw new InvalidDataException("Unknown tensor validation attribute.")
                };
                if (Api.PyDict_SetItemString(arguments, argument.Name, value) != 0) throw Frame.Failed();
            }

            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var parameters = input.Select((_, i) => f.Invoke(graph, "placeholder", f.String("x" + i))).ToArray();
            var valuePort = f.Invoke(graph, "placeholder", f.String("value"));
            var marker = new FxTensor(FxElementType.Float32, [1], BitConverter.GetBytes(1.5f));
            var tensor = codec.Write(marker);
            var actual = input.Select(codec.Write).ToArray();
            var malformed = Example(property, true).Inputs.Select(codec.Write).ToArray();
            nint Kwargs(nint[] tensors)
            {
                var kw = f.Own(Api.PyDict_New());
                if (Api.PyDict_Update(kw, arguments) != 0) throw Frame.Failed();
                for (int i = 0; i < tensors.Length; ++i)
                    if (Api.PyDict_SetItemString(kw, schema.Inputs[i].Name, tensors[i]) != 0) throw Frame.Failed();
                return kw;
            }
            var empty = f.Tuple([]);
            if (f.Own(Api.PyObject_Call(op, empty, Kwargs(actual))) != f.Attr(builtins, "None"))
                throw new InvalidDataException("Unexpected non-void assertion.");
            nint invalid = Api.PyObject_Call(op, empty, Kwargs(malformed));
            if (invalid != 0)
            {
                _ = f.Own(invalid);
                throw new InvalidDataException("The malformed reference was accepted.");
            }
            var error = f.Own(Api.PyErr_GetRaisedException());
            if (Frame.Int64(f.Call(f.Attr(builtins, "isinstance"), error, f.Attr(builtins, "RuntimeError"))) != 1)
                throw new InvalidDataException("Unexpected PyTorch failure for " + schema.Name);

            f.Invoke(graph, "call_function", op, empty, Kwargs(parameters));
            var projected = f.Invoke(graph, "call_function", f.Attr(torch, "square"), f.Tuple([valuePort]));
            f.Invoke(graph, "output", f.Tuple([projected]));
            var args = f.Tuple([.. actual, tensor]);
            var key = session.BindPlan(f, module, args);
            var plan = session.ResolvePlan(f, args, key);
            if (!plan.TensorArguments.AsSpan().SequenceEqual([input.Length]))
                throw new InvalidDataException("A validation-only operand left the sender.");
            try
            {
                _ = session.ResolvePlan(f, f.Tuple([.. malformed, tensor]), key);
                throw new InvalidOperationException("A cached validation ignored the new indices.");
            }
            catch (InvalidDataException) { }
            var output = executor.Execute(plan.Region, [marker], default).Single();
            if (output.Type != FxElementType.Float32 || BitConverter.ToSingle(output.Data) != 2.25f)
                throw new InvalidDataException("Invalid consumer of a validated graph.");
            Console.Error.WriteLine("PASS PyTorch acceptance, rejection and cached FX replay for " + schema.Name);
            ++checks;
        }
        if (checks != 8) throw new InvalidDataException("Missing tensor assertions.");
    }
}
