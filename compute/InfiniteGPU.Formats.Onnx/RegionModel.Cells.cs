using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    // Every result of a cell shares the gate slices and nonlinearities. The
    // provider can fuse these ordinary ops even when the caller uses one port.
    private static void LowerCell(GraphProto graph, NodeProto node, RecurrentCellStep op, long width,
        string?[] destinations)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string[] computed = EmitCell(expr,node.Input,op,CellConstants.Create(expr,width,op.Gru));
        for (int i = 0; i < computed.Length; ++i)
            if (destinations[i] is string name) expr.Assign(name, "Identity", [computed[i]]);
        graph.Node.AddRange(nodes);
    }

    private sealed class CellConstants(string axis,string[] cuts)
    {
        public readonly string Axis = axis;
        public readonly string[] Cuts = cuts;
        public string? One;
        internal static CellConstants Create(OnnxExpression expression,long width,bool gru) =>
            new(expression.Vector(1),[.. Enumerable.Range(0,gru ? 6 : 5).Select(i => expression.Vector(i*width))]);
    }

    // Sharing this emitter keeps the same arithmetic and gate order whether
    // the source was a single ATen cell or a recomputed dense layer.
    private static string[] EmitCell(OnnxExpression expr,IReadOnlyList<string> x,RecurrentCellStep op,
        CellConstants constants,bool reduceBias = true)
    {
        string axis = constants.Axis;
        string[] cuts = constants.Cuts;
        return op.Gru ? Gru() : Lstm();

        string Add(string a, string b) => expr.Call("Add", [a, b]);
        string Sub(string a, string b) => expr.Call("Sub", [a, b]);
        string Mul(string a, string b) => expr.Call("Mul", [a, b]);
        string Complement(string a) => Sub(constants.One ??= expr.Constant(new TensorProto
            { DataType = (int)ScalarType.Float32, FloatData = { 1f } }), a);
        string Part(string gates, int slot) => expr.Call("Slice", [gates, cuts[slot], cuts[slot + 1], axis]);
        string Pack(params string[] parts) => expr.Call("Concat", parts, Integer("axis", 1));
        string Reduce(string gates) => expr.Call("ReduceSum", [gates, cuts[0]], Integer("keepdims", 0));
        string Sigmoid(string x0) => expr.Call("Sigmoid", [x0]);
        string Tanh(string x0) => expr.Call("Tanh", [x0]);
        string ThroughTanh(string upstream, string value) => Mul(upstream, Complement(Mul(value, value)));
        string ThroughSigmoid(string upstream, string value) => Mul(Mul(upstream, Complement(value)), value);

        string[] Gru()
        {
            string reset, update, candidate, previous, hiddenNew;
            if (op.Variant == CellVariant.GruGradient)
            {
                reset = Part(x[1], 0);
                update = Part(x[1], 1);
                candidate = Part(x[1], 2);
                previous = Part(x[1], 3);
                hiddenNew = Part(x[1], 4);
            }
            else
            {
                bool forward = op.Variant == CellVariant.Gru;
                int start = forward ? 0 : 1;
                string input = Add(x[start], x[start + 3]);
                string hidden = Add(x[start + 1], x[start + 4]);
                // CUDA and the differentiable composite have different FP32
                // addition orders. Neither adds the candidate before its reset.
                string gates = forward
                    ? Add(Add(Add(x[0], x[1]), x[3]), x[4])
                    : Add(input, hidden);
                reset = Sigmoid(Part(gates, 0));
                update = Sigmoid(Part(gates, 1));
                hiddenNew = Part(hidden, 2);
                candidate = Tanh(Add(Part(input, 2), Mul(reset, hiddenNew)));
                previous = x[start + 2];
                if (forward)
                    return [Add(candidate, Mul(update, Sub(previous, candidate))),
                        Pack(reset, update, candidate, previous, hiddenNew)];
            }
            string dn = ThroughTanh(Mul(x[0], Complement(update)), candidate);
            string dr = ThroughSigmoid(Mul(dn, hiddenNew), reset);
            string dz = ThroughSigmoid(Mul(x[0], Sub(previous, candidate)), update);
            string inputGrad = Pack(dr, dz, dn);
            string hiddenGrad = Pack(dr, dz, Mul(dn, reset));
            return [inputGrad, hiddenGrad, Mul(x[0], update), Reduce(inputGrad), Reduce(hiddenGrad)];
        }

        string[] Lstm()
        {
            string input, forget, candidate, output, previous, saved;
            if (op.Variant is CellVariant.LstmGradient or CellVariant.LstmGradientImpl)
            {
                input = Part(x[4], 0);
                forget = Part(x[4], 1);
                candidate = Part(x[4], 2);
                output = Part(x[4], 3);
                previous = x[2];
                saved = x[3];
            }
            else
            {
                bool forward = op.Variant == CellVariant.Lstm;
                int start = forward ? 0 : 2;
                int bias = forward ? 3 : 4;
                string gates = Add(Add(Add(x[start], x[start + 1]), x[bias]), x[bias + 1]);
                input = Sigmoid(Part(gates, 0));
                forget = Sigmoid(Part(gates, 1));
                candidate = Tanh(Part(gates, 2));
                output = Sigmoid(Part(gates, 3));
                previous = x[forward ? 2 : 6];
                if (forward)
                {
                    string cell = Add(Mul(forget, previous), Mul(input, candidate));
                    return [Mul(output, Tanh(cell)), cell, Pack(input, forget, candidate, output)];
                }
                saved = x[7];
            }
            string v = Tanh(saved);
            string dc = Add(ThroughTanh(Mul(x[0], output), v), x[1]);
            string combined = Pack(ThroughSigmoid(Mul(dc, candidate), input),
                ThroughSigmoid(Mul(dc, previous), forget),
                ThroughTanh(Mul(dc, input), candidate),
                ThroughSigmoid(Mul(x[0], v), output));
            string state = Mul(dc, forget);
            if (!reduceBias) return [combined,state];
            string biasGrad = Reduce(combined);
            return op.Variant == CellVariant.LstmGradientImpl
                ? [combined, state, biasGrad] : [combined, combined, state, biasGrad, biasGrad];
        }
    }
}
