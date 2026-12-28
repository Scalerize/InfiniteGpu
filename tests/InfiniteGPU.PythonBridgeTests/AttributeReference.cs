using InfiniteGPU.Compute.Operators;
using InfiniteGPU.PythonBridge.CPython;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Ask the pinned TorchScript runtime to resolve a single model attribute operation.
/// The eager wrapper does not always infer type variables and can copy a mutable list argument.
/// Return the live collection as a graph output so changes are observed in the native graph.</summary>
internal static class AttributeReference
{
    internal static (nint Value, nint State) Run(Frame frame, nint torch, LibrarySchema schema, nint[] args, nint sample)
    {
        nint api = frame.Attr(torch, "_C");
        nint graph = frame.Invoke(api, "Graph");
        var ports = new nint[args.Length];
        for (int i = 0; i < ports.Length; ++i)
        {
            ports[i] = frame.Invoke(graph, "addInput", frame.String($"arg{i}"));
            frame.Invoke(ports[i], "setType", TypeOf(args[i]));
        }

        string name = "aten::" + schema.Name;
        nint node = frame.Invoke(graph, "create", frame.String(name), frame.Tuple(ports), frame.Integer(schema.Outputs.Length));
        frame.Invoke(graph, "insertNode", node);
        if (schema.Outputs.Length == 1)
        {
            nint output = frame.Invoke(node, "output");
            frame.Invoke(output, "setType", TypeOf(sample));
            frame.Invoke(graph, "registerOutput", output);
        }

        string expected = (schema.Overload.Length == 0 ? name : name + "." + schema.Overload) + "(";
        if (!Frame.Text(frame.Invoke(node, "schema"), 2048).StartsWith(expected, StringComparison.Ordinal))
            throw new InvalidDataException("A different ATen schema was selected.");
        if (schema.WritesState)
        {
            frame.Invoke(graph, "registerOutput", ports[0]);
            if (schema.Outputs.Length != 0) frame.Invoke(graph, "makeMultiOutputIntoTuple");
        }
        frame.Invoke(graph, "lint");
        nint function = frame.Invoke(api, "_create_function_from_graph", frame.String("attribute_reference"), graph);
        nint result = frame.Call(function, args);
        if (!schema.WritesState) return (result, 0);
        return schema.Outputs.Length == 0 ? (frame.Attr(frame.Import("builtins"), "None"), result) :
            (frame.Item(result, 0), frame.Item(result, 1));

        nint TypeOf(nint value) => frame.Invoke(frame.Invoke(api, "_jit_try_infer_type", value), "type");
    }
}
