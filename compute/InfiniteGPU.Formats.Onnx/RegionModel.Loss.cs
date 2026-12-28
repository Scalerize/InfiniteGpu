using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    // Keep both the prediction and the target as real inputs. No private values
    // become initializers. RegressionLoss accounts for each materialized node.
    private static void LowerLoss(GraphProto graph, NodeProto node, RegressionLoss loss, int elements)
    {
        int serial = 0;
        string difference = Emit("Sub", node.Input[^2], node.Input[^1]);
        float threshold = loss.Transition;
        if (loss.Gradient)
        {
            string upstream = node.Input[0];
            string slope;
            if (loss.Kind == OperationKind.SquaredLossGradient)
            {
                float factor = loss.Reduction == LossReduction.Mean ? 2f / elements : 2;
                slope = Emit("Mul", difference, Scalar(factor));
            }
            else
            {
                string lower = Scalar(-threshold), upper = Scalar(threshold);
                var clipped = Emit("Where", Emit("LessOrEqual", difference, lower), lower, difference);
                slope = Emit("Where", Emit("GreaterOrEqual", difference, upper), upper, clipped);
                if (loss.Kind == OperationKind.SmoothL1LossGradient) slope = Emit("Div", slope, upper);
                if (loss.Reduction == LossReduction.Mean) slope = Emit("Mul", slope, Scalar(1f / elements));
            }
            node.OpType = "Mul";
            node.Input.Clear();
            node.Input.Add(upstream);
            node.Input.Add(slope);
            return;
        }

        node.OpType = loss.Reduction switch
        {
            LossReduction.None => "Identity",
            LossReduction.Sum => "ReduceSum",
            LossReduction.Mean => "ReduceMean",
            _ => throw new InvalidDataException("Invalid loss reduction.")
        };
        if (loss.Reduction != LossReduction.None) node.Attribute.Add(Integer("keepdims", 0));
        node.Input.Clear();
        if (loss.Kind == OperationKind.AbsoluteLoss) node.Input.Add(Emit("Abs", difference));
        else if (loss.Kind == OperationKind.SquaredLoss) node.Input.Add(Emit("Mul", difference, difference));
        else
        {
            string magnitude = Emit("Abs", difference), width = Scalar(threshold);
            string quadratic = Emit("Mul", Emit("Mul", difference, Scalar(.5f)), difference);
            string linear = Emit("Sub", magnitude, Scalar(.5f * threshold));
            if (loss.Kind == OperationKind.SmoothL1Loss) quadratic = Emit("Div", quadratic, width);
            else linear = Emit("Mul", linear, width);
            node.Input.Add(Emit("Where", Emit("Less", magnitude, width), quadratic, linear));
        }

        string Scalar(float value)
        {
            string name = $"{node.Name}_c{serial++}";
            graph.Initializer.Add(new TensorProto { Name = name, DataType = (int)ScalarType.Float32, FloatData = { value } });
            return name;
        }

        string Emit(string operation, params string[] operands)
        {
            string name = $"{node.Name}_loss{serial++}";
            graph.Node.Add(new NodeProto
            {
                Name = name, OpType = operation, Input = { operands }, Output = { name }
            });
            return name;
        }
    }
}
