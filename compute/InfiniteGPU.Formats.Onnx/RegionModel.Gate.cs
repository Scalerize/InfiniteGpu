using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerGate(GraphProto graph, NodeProto node, GatedLinearUnit gate, TensorSpec sample)
    {
        int serial = 0;
        if (gate.Kind == OperationKind.Glu)
        {
            // With a shared Split, DirectML gave zero for a nonzero signal
            // gated by zero logits. Keep distinct producers for these halves
            // so that the optimizer cannot conflate the two output ports.
            int rank = sample.Dimensions.Length;
            long extent = sample.Dimensions[(int)(gate.Axis < 0 ? rank + gate.Axis : gate.Axis)];
            string start = Constant("start", 0), half = Constant("half", extent / 2);
            string end = Constant("end", extent), axis = Constant("axis", gate.Axis);
            var signalHalf = Emit("Slice", node.Input[0], start, half, axis);
            var gateHalf = Emit("Slice", node.Input[0], half, end, axis);
            Finish("Mul", signalHalf, Emit("Sigmoid", gateHalf));
            return;
        }

        var (value, logits) = Halves(node.Input[gate.SampleIndex]);
        var probability = Emit("Sigmoid", logits);
        string saved = node.Input[0];
        if (gate.Kind == OperationKind.GluGradient)
        {
            string one = node.Name + "_one";
            graph.Initializer.Add(new TensorProto { Name = one, DataType = (int)ScalarType.Float32, FloatData = { 1 } });
            var first = Emit("Mul", saved, probability);
            var slope = Emit("Mul", Emit("Sub", one, probability), probability);
            var second = Emit("Mul", Emit("Mul", slope, value), saved);
            Finish("Concat", first, second);
            node.Attribute.Add(Integer("axis", gate.Axis));
            return;
        }

        if (gate.Kind == OperationKind.GluGradientTangent)
        {
            // Differentiate the two halves of GLU's input gradient. grad_x
            // already contains the upstream cotangent multiplied by sigmoid.
            var (firstGradient, _) = Halves(saved);
            var (da, db) = Halves(node.Input[4]);
            string weighted = Emit("Mul", value, probability);
            string adjusted = Emit("Sub", db, Emit("Mul", db, probability));
            string left = Emit("Add", Emit("Mul", node.Input[3], probability), Emit("Mul", firstGradient, adjusted));
            string right = Emit("Add", Emit("Mul", left, Emit("Sub", value, weighted)),
                Emit("Mul", firstGradient, Emit("Sub", Emit("Sub", da, Emit("Mul", da, probability)),
                    Emit("Mul", weighted, adjusted))));
            Finish("Concat", left, right);
            node.Attribute.Add(Integer("axis", gate.Axis));
            return;
        }

        var (direction, displacement) = Halves(node.Input[2]);
        var signal = Emit("Mul", direction, probability);
        var complement = Emit("Sub", displacement, Emit("Mul", probability, displacement));
        Finish("Add", signal, Emit("Mul", saved, complement));

        string Constant(string suffix, long value)
        {
            string name = node.Name + "_" + suffix;
            graph.Initializer.Add(new TensorProto
            {
                Name = name, DataType = (int)ScalarType.Int64, Dims = { 1 }, Int64Data = { value }
            });
            return name;
        }

        (string, string) Halves(string tensor)
        {
            string name = node.Name + "_split" + serial++;
            var split = new NodeProto
            {
                OpType = "Split", Name = name, Input = { tensor }, Output = { name + "_a", name + "_b" },
                Attribute = { Integer("axis", gate.Axis), Integer("num_outputs", 2) }
            };
            graph.Node.Add(split);
            return (split.Output[0], split.Output[1]);
        }

        string Emit(string operation, params string[] operands)
        {
            string name = node.Name + "_gate" + serial++;
            graph.Node.Add(new NodeProto
            {
                Name = name, OpType = operation, Input = { operands }, Output = { name }
            });
            return name;
        }

        void Finish(string operation, string left, string right)
        {
            node.OpType = operation;
            node.Input.Clear();
            node.Input.Add(left);
            node.Input.Add(right);
        }
    }
}
