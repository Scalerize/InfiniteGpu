using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static int LowerControl(GraphProto graph, NodeProto node, ControlFlow control,
        CancellationToken cancellation, bool directMl)
    {
        int opset = 18;
        string[] arguments = [.. node.Input];
        node.Input.Clear();
        switch (control.Kind)
        {
            case OperationKind.If:
                node.Input.Add(arguments[0]);
                Body("then_branch", control.Body, 0, 1);
                Body("else_branch", control.Alternative!, 0, 1 + control.Body.InputCount);
                break;
            case OperationKind.Loop:
                string count = node.Name + "_rounds";
                graph.Initializer.Add(new TensorProto
                {
                    Name = count, DataType = (int)ScalarType.Int64, Int64Data = { control.Rounds }
                });
                int state = control.HasCondition ? 1 : 0;
                node.Input.Add(count);
                node.Input.Add(control.HasCondition ? arguments[0] : "");
                node.Input.Add(arguments[state]);
                Body("body", control.Body, 3, state + 1);
                break;
            case OperationKind.Scan:
                node.Attribute.Add(Integer("num_scan_inputs", 1));
                if (control.Axis != 0) node.Attribute.Add(Vector("scan_input_axes", [control.Axis]));
                if (control.Reverse) node.Attribute.Add(Vector("scan_input_directions", [1]));
                Body("body", control.Body, 2, 2);
                if (control.SingleBatch)
                {
                    // A fixed single-row batch maps Scan-8 to the modern scan contract.
                    string axes = node.Name + "_axes";
                    graph.Initializer.Add(new TensorProto
                    {
                        Name = axes, DataType = (int)ScalarType.Int64, Int64Data = { 0 }, Dims = { 1 }
                    });
                    for (int i = 0; i < 2; ++i)
                    {
                        string squeezed = node.Name + "_slice" + i;
                        graph.Node.Add(new NodeProto
                        {
                            OpType = "Squeeze", Input = { arguments[i], axes }, Output = { squeezed }
                        });
                        node.Input.Add(squeezed);
                    }
                    string destination = node.Output[0];
                    node.Output[0] = node.Name + "_state";
                    graph.Node.Add(node);
                    graph.Node.Add(new NodeProto
                    {
                        OpType = "Unsqueeze", Input = { node.Output[0], axes }, Output = { destination }
                    });
                    return opset;
                }
                node.Input.Add(arguments[0]);
                node.Input.Add(arguments[1]);
                break;
            default: throw new InvalidDataException("Unknown control.");
        }
        graph.Node.Add(node);
        return opset;

        // Only the fresh model emitted by the common backend enters this scope. Names of
        // formal arguments and internal values must never shadow the enclosing region.
        void Body(string key, Region program, int formals, int captured)
        {
            var model = Build(program, cancellation, directMl);
            opset = Math.Max(opset, checked((int)model.OpsetImport.Single().Version));
            var body = model.Graph;
            string prefix = node.Name + "_" + key + "_";
            body.Name = prefix + "body";
            var captures = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = formals; i < program.InputCount; ++i)
                captures.Add(body.Input[i].Name, arguments[captured++]);
            while (body.Input.Count > formals) body.Input.RemoveAt(body.Input.Count - 1);
            foreach (var port in body.Input) port.Name = Local(port.Name);
            foreach (var port in body.Output) port.Name = Local(port.Name);
            foreach (var value in body.ValueInfo) value.Name = Local(value.Name);
            foreach (var value in body.Initializer) value.Name = Local(value.Name);
            foreach (var step in body.Node)
            {
                cancellation.ThrowIfCancellationRequested();
                if (step.Attribute.Any(a => a.G != null || a.Graphs.Count > 0))
                    throw new InvalidDataException("A control body must be flat.");
                step.Name = Local(step.Name);
                for (int i = 0; i < step.Input.Count; ++i) step.Input[i] = Local(step.Input[i]);
                for (int i = 0; i < step.Output.Count; ++i) step.Output[i] = Local(step.Output[i]);
            }
            node.Attribute.Add(new AttributeProto { Name = key, Type = AttributeKind.Graph, G = body });

            string Local(string name) => name.Length == 0 ? "" : captures.GetValueOrDefault(name) ?? prefix + name;
        }
    }
}
