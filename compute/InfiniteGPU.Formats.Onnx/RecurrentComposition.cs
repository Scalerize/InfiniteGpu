using InfiniteGPU.Compute.Operators;
using global::Onnx;
using static InfiniteGPU.Formats.Onnx.OnnxExpression;

namespace InfiniteGPU.Formats.Onnx;

/// <summary>One ONNX-normalized layer, expressed only in dense tensor primitives.</summary>
internal sealed class RecurrentComposition(OnnxExpression expression, RecurrentLayer op, long batch, long frames)
{
    private readonly Dictionary<long, string> indices = [];
    private readonly Dictionary<long, string> offsets = [];
    private readonly Dictionary<float, string> scalars = [];
    private readonly long width = op.HiddenSize;

    internal void Emit(NodeProto layer, bool batchFirst, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string Input(int i) => layer.Input.Count > i ? layer.Input[i] : "";
        bool Requested(int i) => layer.Output.Count > i && layer.Output[i].Length != 0;
        string Sequence(string input) => batchFirst ? Transpose(input, 1, 0, 2) : input;
        string x = Sequence(Input(0));
        long columns = op.Gates * width;
        var sequences = new string[op.Directions];
        var hidden = new string[op.Directions];
        var cells = new string[op.Directions];
        string statePort = Requested(1) || Requested(2) ? expression.Vector(1, batch, width) : "";
        string frameShape = Requested(0) ? expression.Vector(1, 1, batch, width) : "";
        string lengths = Input(4).Length == 0 ? "" : Reshape(Input(4), expression.Vector(batch, 1));
        string? empty = null;
        string Zeros() => empty ??= expression.Call("Expand", [Scalar(0), expression.Vector(batch, width)]);

        for (int d = 0; d < op.Directions; d++)
        {
            bool reverse = d == 1 || op.Direction == RecurrentDirection.Reverse;
            string State(int i) => Input(i).Length == 0 ? Zeros() : Row(Sequence(Input(i)), d);
            string h = State(5);
            string c = op.States == 2 ? State(6) : "";
            string w = Transpose(Row(Input(1), d), 1, 0);
            string r = Transpose(Row(Input(2), d), 1, 0);
            string projection = Product(x, w);
            string bias = "";
            if (Input(3).Length != 0)
            {
                string joint = Row(Input(3), d);
                projection = Add(projection, Slice(joint, 0, columns));
                bias = Slice(joint, columns, 2 * columns);
            }
            string peepholes = Input(7).Length == 0 ? "" : Row(Input(7), d);
            string resetMatrix = "", resetBias = "";
            if (op.Kind == OperationKind.GRU && !op.LinearBeforeReset)
            {
                resetMatrix = Gate(r, 2);
                r = Slice(r, 0, 2 * width);
                if (bias.Length != 0)
                {
                    resetBias = Gate(bias, 2);
                    bias = Slice(bias, 0, 2 * width);
                }
            }

            var sequence = Requested(0) ? new string[checked((int)frames)] : null;
            for (int t = 0; t < frames; t++)
            {
                token.ThrowIfCancellationRequested();
                int index = reverse ? (int)frames - 1 - t : t;
                string sample = Row(projection, index);
                string previous = Product(h, r);
                if (bias.Length != 0) previous = Add(previous, bias);
                string next;
                string nextCell = "";
                if (op.Kind == OperationKind.LSTM)
                    (next, nextCell) = Lstm(Add(sample, previous), c, peepholes);
                else if (op.Kind == OperationKind.GRU)
                    next = Gru(sample, previous, h, resetMatrix, resetBias);
                else
                    next = Activate(op.Relu ? "Relu" : "Tanh", Add(sample, previous));

                // Ragged sequences use the original time index, including during reverse traversal.
                // Padding never changes persistent state and never exposes the last valid value.
                string output = next;
                if (lengths.Length != 0)
                {
                    string time = expression.Constant(new TensorProto { DataType = 6, Int32Data = { index } });
                    string active = expression.Call("Less", [time, lengths]);
                    h = Where(active, next, h);
                    if (op.States == 2) c = Where(active, nextCell, c);
                    if (sequence != null) output = Where(active, next, Scalar(0));
                }
                else
                {
                    h = next;
                    c = nextCell;
                }
                if (sequence != null) sequence[index] = Reshape(output, frameShape);
            }
            if (sequence != null) sequences[d] = Stack(sequence, 0);
            if (Requested(1)) hidden[d] = Reshape(h, statePort);
            if (Requested(2)) cells[d] = Reshape(c, statePort);
        }

        if (Requested(0))
        {
            string joined = Stack(sequences, 1);
            Assign(0, batchFirst ? Transpose(joined, 2, 0, 1, 3) : joined);
        }
        if (Requested(1)) Assign(1, Sequence(Stack(hidden, 0)));
        if (Requested(2)) Assign(2, Sequence(Stack(cells, 0)));

        void Assign(int i, string value) => expression.Assign(layer.Output[i], "Identity", [value]);
    }

    private (string Hidden, string Cell) Lstm(string values, string previous, string peepholes)
    {
        // ONNX orders gates IOFC and peepholes IOF. The output gate sees the new cell.
        string InputGate(int index, string state)
        {
            string value = Gate(values, index);
            if (peepholes.Length > 0) value = Add(value, Multiply(Gate(peepholes, index), state));
            return Activate("Sigmoid", value);
        }
        string i = InputGate(0, previous);
        string f = op.CoupleInputForget ? Complement(i) : InputGate(2, previous);
        string candidate = Activate("Tanh", Gate(values, 3));
        string cell = Add(Multiply(f, previous), Multiply(i, candidate));
        string output = Multiply(InputGate(1, cell), expression.Call("Tanh", [cell]));
        return (output, cell);
    }

    private string Gru(string x, string previous, string h, string matrix, string bias)
    {
        string GateActivation(int i) => Activate("Sigmoid", Add(Gate(x, i), Gate(previous, i)));
        string update = GateActivation(0);
        string reset = GateActivation(1);
        string input;
        if (op.LinearBeforeReset)
            input = Multiply(reset, Gate(previous, 2));
        else
        {
            input = Product(Multiply(reset, h), matrix);
            if (bias.Length != 0) input = Add(input, bias);
        }
        string candidate = Activate("Tanh", Add(Gate(x, 2), input));
        return Add(Multiply(Complement(update), candidate), Multiply(update, h));
    }

    private string Activate(string name, string x)
    {
        if (op.Clip is { } limit) x = expression.Call("Clip", [x, Scalar(-limit), Scalar(limit)]);
        return expression.Call(name, [x]);
    }

    private string Scalar(float x)
    {
        if (!scalars.TryGetValue(x, out string? value))
            scalars[x] = value = expression.Constant(new TensorProto { DataType = 1, FloatData = { x } });
        return value;
    }

    private string Offset(long n)
    {
        if (!offsets.TryGetValue(n, out string? value)) offsets[n] = value = expression.Vector(n);
        return value;
    }

    private string Row(string input, int i)
    {
        if (!indices.TryGetValue(i, out string? value)) indices[i] = value = expression.Long(i);
        return expression.Call("Gather", [input, value]);
    }

    private string Gate(string source, int index) => Slice(source, index * width, (index + 1) * width);
    private string Slice(string input, long first, long end) =>
        expression.Call("Slice", [input, Offset(first), Offset(end), Offset(-1)]);
    private string Where(string condition, string yes, string no) => expression.Call("Where", [condition, yes, no]);
    private string Complement(string value) => expression.Call("Sub", [Scalar(1), value]);
    private string Reshape(string input, string shape) => expression.Call("Reshape", [input, shape]);
    private string Product(string x, string y) => expression.Call("MatMul", [x, y]);
    private string Multiply(string x, string y) => expression.Call("Mul", [x, y]);
    private string Add(string x, string y) => expression.Call("Add", [x, y]);
    private string Stack(string[] values, int axis) =>
        values.Length == 1 ? values[0] : expression.Call("Concat", values, Integer("axis", axis));
    private string Transpose(string input, params long[] axes) => expression.Call("Transpose", [input],
        new AttributeProto { Name = "perm", Type = AttributeProto.Types.AttributeType.Ints, Ints = { axes } });
}
