using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Region = InfiniteGPU.Runtime.TensorRegion;
using Onnx;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    // Normalize weights and states once. Providers can use the native layer or its dense equivalent.
    private static int LowerRecurrent(GraphProto graph, Region region, int first, RecurrentLayer op,
        bool expand, CancellationToken token)
    {
        int last = first;
        while (region.SharesRecurrent(last + 1)) ++last;
        var step = region.Steps[first];
        string[] input = step.Inputs.Select(Name).ToArray();
        var execution = new RecurrentExecution(op, step.Inputs.Select(i => region.Values[i]).ToArray());
        var (frames, batch, columns, width, directions) = execution.Geometry;
        var nodes = new List<NodeProto>();
        var names = new RegionNames($"step_{first}");
        var expr = new OnnxExpression("", names, nodes);
        string x = input[0], lengths = "", restore = "";
        bool grouped = op.Layout == RecurrentLayout.Grouped;
        bool cell = op.Layout == RecurrentLayout.Cell;
        int port = 1;
        switch (op.Layout)
        {
            case RecurrentLayout.Cell:
                x = Reshape(x, 1, batch, columns);
                break;
            case RecurrentLayout.Packed:
                (x, lengths, restore) = Pad(x, input[port++], region.Values[step.Inputs[0]].Dimensions[0]);
                break;
            default:
                if (op.BatchFirst) x = Permute(x, 1, 0, 2);
                break;
        }

        string h0 = "", c0 = "", peepholes = "";
        List<string> hidden = [], cells = [];
        if (!grouped)
        {
            h0 = input[port++];
            if (op.States == 2) c0 = input[port++];
        }

        for (int layer = 0; layer < op.Layers; ++layer)
        {
            token.ThrowIfCancellationRequested();
            string w, r, b = "", h, c;
            if (grouped)
            {
                w = input[port++];
                r = input[port++];
                if (op.Ports.Bias) b = input[port++];
                if (op.Ports.Lengths) lengths = input[port++];
                h = op.Ports.Hidden ? GroupedState(input[port++]) : "";
                c = op.Ports.Cell ? GroupedState(input[port++]) : "";
                if (op.Ports.Peepholes) peepholes = input[port++];
            }
            else
            {
                long features = layer == 0 ? columns : directions * width;
                w = Weights(port, features);
                r = Weights(port + 1, width);
                if (op.Ports.Bias)
                    b = expr.Call("Concat", [Weights(port + 2, null), Weights(port + 3, null)], Integer("axis", 1));
                port += op.Directions * op.Matrices;
                h = LayerState(h0, layer);
                c = op.States == 2 ? LayerState(c0, layer) : "";
            }

            var kernel = new NodeProto
            {
                Name = names.NewNode("layer"), OpType = op.Kind.ToString(),
                Input = { x, w, r, b, lengths, h },
                Output = { names.NewNode("sequence"), names.NewNode("hidden") },
                Attribute = { Integer("hidden_size", width) }
            };
            if (op.Kind == OperationKind.LSTM)
            {
                kernel.Input.Add(c);
                kernel.Input.Add(peepholes);
                kernel.Output.Add(names.NewNode("cell"));
                if (op.CoupleInputForget) kernel.Attribute.Add(Integer("input_forget", 1));
                cells.Add(kernel.Output[2]);
            }
            if (op.LinearBeforeReset) kernel.Attribute.Add(Integer("linear_before_reset", 1));
            if (op.Clip is { } clip) kernel.Attribute.Add(Float("clip", clip));
            if (op.Relu)
            {
                var relu = new AttributeProto { Name = "activations", Type = AttributeKind.Strings };
                for (int i = 0; i < directions; i++) relu.Strings.Add(ByteString.CopyFromUtf8("Relu"));
                kernel.Attribute.Add(relu);
            }
            if (op.Direction != RecurrentDirection.Forward)
                kernel.Attribute.Add(new AttributeProto
                {
                    Name = "direction", Type = AttributeKind.String,
                    S = ByteString.CopyFromUtf8(op.Direction == RecurrentDirection.Reverse ? "reverse" : "bidirectional")
                });
            if (expand)
                new RecurrentComposition(expr, op, batch, frames).Emit(kernel, batchFirst: false, token);
            else
                nodes.Add(kernel);
            hidden.Add(kernel.Output[1]);
            x = kernel.Output[0];
            if (!cell && !grouped)
                x = Reshape(directions == 1 ? x : Permute(x, 0, 2, 1, 3), frames, batch, directions * width);
        }

        for (int current = first; current <= last; ++current)
        {
            var projection = ((RecurrentLayer)region.Steps[current].Operation).Output;
            string value;
            if (projection == RecurrentOutput.Sequence)
            {
                value = x;
                if (grouped && op.BatchFirst) value = Permute(x, 2, 0, 1, 3);
                else if (op.BatchFirst) value = Permute(x, 1, 0, 2);
                else if (restore.Length != 0)
                    value = expr.Call("Gather", [Reshape(x, frames * batch, directions * width), restore]);
            }
            else
            {
                var states = projection == RecurrentOutput.Hidden ? hidden : cells;
                value = states.Count == 1 ? states[0] : expr.Concat([.. states]);
                if (cell) value = Reshape(value, batch, width);
                if (grouped) value = GroupedState(value);
            }
            expr.Assign(Name(region.InputCount + current), "Identity", [value]);
        }
        graph.Node.AddRange(nodes);
        return last;

        string Reshape(string value, params long[] axes) => expr.Call("Reshape", [value, expr.Vector(axes)]);
        string Permute(string value, params long[] axes) => expr.Call("Transpose", [value], Vector("perm", axes));
        string GroupedState(string value) => op.BatchFirst ? Permute(value, 1, 0, 2) : value;

        string LayerState(string value, int layer)
        {
            if (cell) return Reshape(value, 1, batch, width);
            if (op.Layers == 1) return value;
            long start = layer * directions;
            string indices = directions == 1 ? expr.Vector(start) : expr.Vector(start, start + 1);
            return expr.Call("Gather", [value, indices]);
        }

        string Weights(int start, long? features)
        {
            long length = features ?? 1;
            var parts = new string[directions];
            for (int d = 0; d < directions; ++d)
            {
                string matrix = input[start + d * op.Matrices];
                // FBGEMM's packed matrices store binary16. Round the two
                // weights once per layer/direction. The biases stay in FP32.
                if (op.HalfWeights && features.HasValue)
                    matrix = expr.Cast(expr.Cast(matrix,(int)TensorProto.Types.DataType.Float16),
                        (int)TensorProto.Types.DataType.Float);
                string groupedGates = Reshape(matrix, op.Gates, width, length);
                if (op.Gates != 1)
                {
                    string order = op.Kind == OperationKind.LSTM ? expr.Vector(0, 3, 1, 2) : expr.Vector(1, 0, 2);
                    groupedGates = expr.Call("Gather", [groupedGates, order]);
                }
                parts[d] = features.HasValue ? Reshape(groupedGates, 1, op.Gates * width, length) :
                    Reshape(groupedGates, 1, op.Gates * width);
            }
            return directions == 1 ? parts[0] : expr.Concat(parts);
        }

        (string Data, string Lengths, string Restore) Pad(string data, string active, long count)
        {
            // Validated packed extents fit Int32. A parallel prefix sum and a binary
            // search avoid requiring a device scatter or a native CumSum implementation.
            string Index(long n) => expr.Constant(new TensorProto { DataType = 6, Int32Data = { checked((int)n) } });
            string zero = Index(0), one = Index(1), stride = Index(batch);
            string Add(string a, string b) => expr.Call("Add", [a, b]);
            string Sub(string a, string b) => expr.Call("Sub", [a, b]);
            string Mul(string a, string b) => expr.Call("Mul", [a, b]);
            string Gather(string a, string b) => expr.Call("Gather", [a, b]);
            string Before(string left, string right) => expr.Call("Less", [left, right]);
            string Select(string test, string yes, string no) => expr.Call("Where", [test, yes, no]);
            active = expr.Cast(active, 6);
            string prefix = active;
            long jump = 1;
            for (; jump < frames; jump *= 2)
            {
                token.ThrowIfCancellationRequested();
                string head = expr.Call("Slice", [prefix, expr.Vector(0), expr.Vector(frames - jump)]);
                string zeros = expr.Call("Expand", [zero, expr.Vector(jump)]);
                prefix = Add(prefix, expr.Concat(zeros, head));
            }
            string starts = Sub(prefix, active);
            string columnsInBatch = expr.Call("Range", [zero, stride, one]);
            string valid = Before(columnsInBatch, Reshape(active, frames, 1));
            string sizes = expr.Call("ReduceSum", [expr.Cast(valid, 6), expr.Vector(0)], Integer("keepdims", 0));
            string flat = Add(Reshape(starts, frames, 1), columnsInBatch);
            string values = Gather(data, Select(valid, flat, zero));

            // Find the last row whose start is <= each packed offset. Padding is
            // nonnegative since a row never contains more than 'batch' items.
            string indices = expr.Call("Range", [zero, Index(count), one]);
            string row = Mul(indices, zero);
            string lastRow = Index(frames - 1);
            for (jump /= 2; jump > 0; jump /= 2)
            {
                string candidate = expr.Call("Min", [Add(row, Index(jump)), lastRow]);
                row = Select(Before(indices, Gather(starts, candidate)), row, candidate);
            }
            string skips = Sub(Mul(row, stride), Gather(starts, row));
            return (values, sizes, Add(indices, skips));
        }
    }
}
