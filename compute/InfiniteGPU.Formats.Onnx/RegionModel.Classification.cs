using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    // Keep an explicit mask. Multiplying an ignored non-finite score by
    // zero would otherwise contaminate the loss of the remaining samples.
    private static void LowerClassification(GraphProto graph, NodeProto node, ClassIndexLoss loss)
    {
        int serial = 0;
        string scores = node.Input[loss.Scores], labels = node.Input[loss.Labels];
        string ignore = Emit("Equal", [labels, Index(loss.IgnoreIndex ?? -1)]);
        string zero = Scalar(0);
        if (loss.ReturnWeight)
        {
            string classes = Emit("Shape", [scores], Integer("start", 1), Integer("end", 2));
            string skip = Emit("Or", [ignore, Emit("GreaterOrEqual", [labels, classes])]);
            string mass = loss.Weighted
                ? Emit("Gather", [node.Input[loss.Weights], Emit("Where", [skip, Index(0), labels])])
                : Scalar(1);
            Finish("ReduceSum", [Emit("Where", [skip, zero, mass])], Integer("keepdims", 0));
            return;
        }

        string safe = Emit("Where", [ignore, Index(0), labels]);
        string? weight = loss.Weighted ? Emit("Gather", [node.Input[loss.Weights], safe]) : null;
        string axis = Index(1, vector: true);
        string positions = Emit("Unsqueeze", [safe, axis]);
        if (loss.Gradient)
        {
            string factor = Emit("Neg", [Emit("Div", [node.Input[0], node.Input[^1]])]);
            if (weight != null) factor = Emit("Mul", [factor, weight]);
            string updates = Emit("Unsqueeze", [Emit("Where", [ignore, zero, factor]), axis]);
            string initial = Emit("ConstantOfShape", [Emit("Shape", [scores])]);
            Finish("ScatterElements", [initial, positions, updates], Integer("axis", 1));
            return;
        }

        if (loss.Logits) scores = Emit("LogSoftmax", [scores], Integer("axis", 1));
        string selected = Emit("GatherElements", [scores, positions], Integer("axis", 1));
        string value = Emit("Squeeze", [selected, axis]);
        if (weight != null) value = Emit("Mul", [value, weight]);
        // Express the order of the ONNX function body explicitly. A negative
        // zero initializer can be folded into positive zero by an optimizer.
        string losses = loss.NegativeIgnoredZero
            ? Emit("Neg", [Emit("Where", [ignore, zero, value])])
            : Emit("Where", [ignore, zero, Emit("Neg", [value])]);
        if (loss.Reduction == LossReduction.None) Finish("Identity", [losses]);
        else if (loss.Reduction == LossReduction.Sum) Finish("ReduceSum", [losses], Integer("keepdims", 0));
        else
        {
            string mass = Emit("Where", [ignore, zero, weight ?? Scalar(1)]);
            string numerator = Emit("ReduceSum", [losses], Integer("keepdims", 0));
            string denominator = Emit("ReduceSum", [mass], Integer("keepdims", 0));
            Finish("Div", [numerator, denominator]);
        }

        string Index(long number, bool vector = false)
        {
            var tensor = new TensorProto
            {
                Name = node.Name + "_index" + serial++, DataType = (int)ScalarType.Int64, Int64Data = { number }
            };
            if (vector) tensor.Dims.Add(1);
            graph.Initializer.Add(tensor);
            return tensor.Name;
        }

        string Scalar(float number)
        {
            string id = node.Name + "_float" + serial++;
            graph.Initializer.Add(new TensorProto { Name = id, DataType = (int)ScalarType.Float32, FloatData = { number } });
            return id;
        }

        string Emit(string operation, string[] arguments, params AttributeProto[] attributes)
        {
            string id = node.Name + "_loss" + serial++;
            graph.Node.Add(new NodeProto
            {
                Name = id, OpType = operation, Input = { arguments }, Output = { id }, Attribute = { attributes }
            });
            return id;
        }

        void Finish(string operation, string[] arguments, params AttributeProto[] attributes)
        {
            node.OpType = operation;
            node.Input.Clear();
            node.Input.AddRange(arguments);
            node.Attribute.AddRange(attributes);
        }
    }
}
