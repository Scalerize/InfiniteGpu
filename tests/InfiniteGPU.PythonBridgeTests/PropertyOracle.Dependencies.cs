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
    private static (FxTensor[] Inputs, AtenArguments Settings) Condition(
        LibrarySchema schema, TensorProperty property, bool malformed)
    {
        var marker = new FxTensor(FxElementType.Float32, [2], MemoryMarshal.AsBytes((ReadOnlySpan<float>)[1.5f, -2.25f]).ToArray());
        var message = new AtenText("assert_msg", "fixture");
        switch (property)
        {
            case TensorProperty.AssertMetadata:
                return ([new(malformed ? FxElementType.Int32 : FxElementType.Float32, [2, 3], new byte[24])],
                    new(new AtenIntegers("size", [2, 3]), new AtenIntegers("stride", [3, 1]),
                        new AtenType("dtype", ScalarType.Float32), new AtenText("device", "cpu"), new AtenText("layout", "strided")));
            case TensorProperty.AssertAsync:
            case TensorProperty.AssertWithDependency:
                var flag = new FxTensor(FxElementType.Float32, [1], BitConverter.GetBytes(malformed ? 0f : -2f));
                var args = schema.Overload == "msg" ? new AtenArguments(message) : new AtenArguments();
                return (TensorAssertions.ReturnsDependency(property) ? [flag, marker] : [flag], args);
            case TensorProperty.AssertScalarWithDependency:
                return ([marker], new(new AtenFlag("self", !malformed), message));
            case TensorProperty.RangeWithDependency:
                return ([marker], new(new AtenInteger("size", malformed ? 4 : -1),
                    new AtenInteger("min", -3), new AtenInteger("max", 3)));
            case TensorProperty.SizeWithDependency:
                return ([marker], new(new AtenInteger("size", malformed ? -1 : 0),
                    new AtenNone("min"), new AtenInteger("max", 3)));
            default: throw new InvalidDataException("Unknown guard.");
        }
    }

    internal static void Dependencies(string runtime, string model)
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
            if (AtenOperations.PropertyKind(schema) is not { } property ||
                !TensorAssertions.Handles(property) || property < TensorProperty.AssertAsync) continue;
            bool functional = TensorAssertions.ReturnsDependency(property);
            string? scalar = property switch
            {
                TensorProperty.AssertScalarWithDependency => "self",
                TensorProperty.RangeWithDependency or TensorProperty.SizeWithDependency => "size",
                _ => null
            };
            var op = f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
            var (input, settings) = Condition(schema, property, false);
            var (bad, rejected) = Condition(schema, property, true);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var parameters = input.Select((_, i) => f.Invoke(graph, "placeholder", f.String("x" + i))).ToArray();
            nint variable = scalar == null ? 0 : f.Invoke(graph, "placeholder", f.String("scalar_value"));
            nint external = functional ? 0 : f.Invoke(graph, "placeholder", f.String("value"));
            var marker = functional ? input[^1] : new FxTensor(FxElementType.Float32, [1], BitConverter.GetBytes(1.5f));
            var actual = input.Select(codec.Write).ToArray();
            var malformed = bad.Select(codec.Write).ToArray();

            nint Value(AtenArgument argument) => argument switch
            {
                AtenNone => f.Attr(builtins, "None"),
                AtenText { Name: "device" } => f.Invoke(torch, "device", f.String("cpu")),
                AtenText { Name: "layout" } => f.Attr(torch, "strided"),
                AtenText => f.String("This fixture message must not leave the sender in a compiled program."),
                AtenType => f.Attr(torch, "float32"),
                AtenFlag flag => f.Boolean(flag.Value),
                AtenInteger i => f.Integer((int)i.Value),
                AtenIntegers axes => f.Tuple([.. axes.Values.Select(x => f.Integer((int)x))]),
                _ => throw new InvalidDataException("Unknown validation setting.")
            };
            nint Keyed(nint[] tensors, AtenArguments arguments, bool symbolic)
            {
                var kw = f.Own(Api.PyDict_New());
                foreach (var argument in arguments.Values)
                {
                    var attributeValue = symbolic && argument.Name == scalar ? variable : Value(argument);
                    if (Api.PyDict_SetItemString(kw, argument.Name, attributeValue) != 0) throw Frame.Failed();
                }
                for (int i = 0; i < tensors.Length; ++i)
                    if (Api.PyDict_SetItemString(kw, schema.Inputs[i].Name, tensors[i]) != 0) throw Frame.Failed();
                return kw;
            }
            nint Args(nint[] tensors, AtenArguments arguments)
            {
                var list = tensors.ToList();
                if (scalar != null) list.Add(Value(arguments.Values.Single(a => a.Name == scalar)));
                if (!functional) list.Add(codec.Write(marker));
                return f.Tuple([.. list]);
            }
            var empty = f.Tuple([]);
            var value = f.Own(Api.PyObject_Call(op, empty, Keyed(actual, settings, false)));
            if (functional)
            {
                int budget = 4096;
                var copy = codec.Read(value, ref budget);
                if (copy.Type != marker.Type || !copy.Shape.AsSpan().SequenceEqual(marker.Shape) ||
                    !copy.Data.AsSpan().SequenceEqual(marker.Data) || Frame.Int64(f.Invoke(value, "is_set_to", actual[^1])) != 0)
                    throw new InvalidDataException("The native dependency is not an independent copy.");
            }
            else if (value != f.Attr(builtins, "None")) throw new InvalidDataException("Expected a void native guard.");
            var invalid = Api.PyObject_Call(op, empty, Keyed(malformed, rejected, false));
            if (invalid != 0)
            {
                _ = f.Own(invalid);
                throw new InvalidDataException("The native guard accepted a malformed argument.");
            }
            var error = f.Own(Api.PyErr_GetRaisedException());
            if (Frame.Int64(f.Call(f.Attr(builtins, "isinstance"), error, f.Attr(builtins, "RuntimeError"))) != 1)
                throw new InvalidDataException("Unexpected PyTorch failure for " + schema.Name);
            if (property == TensorProperty.SizeWithDependency)
            {
                // Even a valid zero size must be rejected if the declared
                // maximum is 2. A maximum of 3 succeeded above.
                var small = new AtenArguments(new AtenInteger("size", 0), new AtenNone("min"), new AtenInteger("max", 2));
                if (Api.PyObject_Call(op, empty, Keyed(actual, small, false)) != 0)
                    throw new InvalidDataException("A maximum of two was accepted as an unconstrained size.");
                var error2 = f.Own(Api.PyErr_GetRaisedException());
                if (Frame.Int64(f.Call(f.Attr(builtins, "isinstance"), error2, f.Attr(builtins, "RuntimeError"))) != 1)
                    throw new InvalidDataException("Unexpected native size validation error.");
            }
            var validation = f.Invoke(graph, "call_function", op, empty, Keyed(parameters, settings, true));
            var output = functional ? validation : f.Invoke(graph, "call_function", f.Attr(torch, "square"), f.Tuple([external]));
            f.Invoke(graph, "output", f.Tuple([output]));
            var args = Args(actual, settings);
            var key = session.BindPlan(f, module, args);
            var plan = session.ResolvePlan(f, args, key);
            if (!plan.TensorArguments.AsSpan().SequenceEqual([functional ? input.Length - 1 : input.Length]) ||
                plan.Region.Steps.Count != 1 || functional && plan.Region.Steps[0].Call?.Name != "clone")
                throw new InvalidDataException("An assertion or its private input escaped the sender.");
            try
            {
                _ = session.ResolvePlan(f, Args(malformed, rejected), key);
                throw new InvalidOperationException("The cached assertion ignored a changed argument.");
            }
            catch (InvalidDataException) { }
            var result = executor.Execute(plan.Region, [marker], default).Single();
            if (result.Type != marker.Type || !result.Shape.AsSpan().SequenceEqual(marker.Shape) ||
                !result.Data.AsSpan().SequenceEqual(functional ? marker.Data : BitConverter.GetBytes(2.25f)))
                throw new InvalidDataException("Invalid consumer of a validated graph.");
            Console.Error.WriteLine($"PASS PyTorch acceptance, rejection and cached FX replay for {schema.Name}.{schema.Overload}");
            ++checks;
        }
        if (checks != 7) throw new InvalidDataException("Missing dependency assertions.");
    }
}
