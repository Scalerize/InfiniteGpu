using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

// Evaluate exactly the same factory and writer on a traced FX graph and
// native PyTorch. The caller only inspects the storage after the final write.
internal static class AllocationReference
{
    internal static (FxRegion Parsed, List<nint> Buffers) Evaluate(Frame f, nint torch, nint aten, FxCompiler compiler,
        Tensors codec, FxRegion program, FxTensor[] inputs, int calls)
    {
        var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        var module = f.Invoke(f.Import("types"), "SimpleNamespace");
        Frame.Set(module, "graph", graph);
        var symbols = inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String("x" + i))).ToList();
        var buffers = inputs.Select(codec.Write).ToList();
        foreach (var step in program.Steps)
        {
            var call = step.Call!;
            var op = f.Attr(f.Attr(aten, call.Name), call.Overload.Length == 0 ? "default" : call.Overload);
            symbols.Add(Invoke(symbols, true));
            buffers.Add(Invoke(buffers, false));

            nint Invoke(List<nint> values, bool symbolic)
            {
                var arguments = f.Own(Api.PyDict_New());
                var schema = call.Resolve();
                string first = schema.Attributes.FirstOrDefault(a => a.Position == 0)?.Name ?? schema.Inputs[0].Name;
                nint positional = 0;
                void Set(string key, nint value)
                {
                    if (key == first) positional = value;
                    else if (Api.PyDict_SetItemString(arguments, key, value) != 0) throw Frame.Failed();
                }
                for (int i = 0; i < call.Slots.Length; i++)
                    Set(schema.Inputs[i].Name, values[call.Slots[i]]);
                foreach (var arg in call.Arguments.Values)
                    Set(arg.Name, arg switch
                    {
                        AtenIntegers shape => f.Tuple([.. shape.Values.Select(x => f.Integer((int)x))]),
                        AtenInteger operand => f.Integer((int)operand.Value),
                        AtenType type => f.Attr(torch, type.Value == ScalarType.Int8 ? "qint8" : "quint8"),
                        AtenNumber scalar => f.Own(Api.PyFloat_FromDouble(scalar.Value)),
                        _ => throw new InvalidDataException("Unknown buffer attribute.")
                    });
                if (positional == 0) throw new InvalidDataException("A positional buffer operand is missing.");
                var args = f.Tuple([positional]);
                return symbolic ? f.Invoke(graph, "call_function", op, args, arguments)
                    : f.Own(Api.PyObject_Call(op, args, arguments));
            }
        }
        f.Invoke(graph, "output", f.Tuple([symbols[^1]]));
        var parsed = compiler.Read(f, calls, module).Region;
        return (parsed, buffers);
    }
}
