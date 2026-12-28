using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;
using DataType = Onnx.TensorProto.Types.DataType;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerStatistics(GraphProto graph, NodeProto result, StatisticalReduction operation,
        TensorSpec source, TensorSpec output, string? pairedMean)
    {
        string prefix = result.Name + "_stats_";
        string x = result.Input[0];
        string? axes = null;
        if (!operation.Axes.IsEmpty)
        {
            axes = prefix + "axes";
            var vector = new TensorProto
            {
                Name = axes, DataType = (int)DataType.Int64, Dims = { operation.Axes.Length }
            };
            vector.Int64Data.AddRange(operation.Axes);
            graph.Initializer.Add(vector);
        }

        if (operation.Logical)
        {
            string mask = source.Type == ScalarType.Bool ? x :
                Emit("Not", "mask", [Emit("Equal", "zeroes", [x, Zero()])]);
            if (operation.Elementwise)
            {
                Finish("Identity", mask);
                return;
            }
            string numeric = Cast("values", mask, DataType.Float);
            string reduced = Reduce(operation.Kind == OperationKind.ReduceAll ? "ReduceMin" : "ReduceMax",
                "reduced", numeric, operation.KeepDimensions);
            Finish("Cast", reduced);
            result.Attribute.Add(Integer("to", (int)DataType.Bool));
            return;
        }
        if (operation.Centered)
        {
            // Accumulate in double. Squaring FP32 before subtracting the mean
            // loses nearby values at large offsets and overflows for large inputs.
            string value = Cast("promote", x, DataType.Double);
            if (operation.ReturnMean)
            {
                Finish("Cast", Reduce("ReduceMean", "mean", value, operation.KeepDimensions));
                result.Attribute.Add(Integer("to", (int)DataType.Float));
                return;
            }
            string mean = Reduce("ReduceMean", "mean", value, true);
            if (pairedMean != null)
            {
                var projection = operation.KeepDimensions ? mean :
                    Emit("Squeeze", "project", axes == null ? [mean] : [mean, axes]);
                graph.Node.Add(new NodeProto
                {
                    Name = prefix + "paired", OpType = "Cast", Input = { projection }, Output = { pairedMean },
                    Attribute = { Integer("to", (int)DataType.Float) }
                });
            }
            string delta = Emit("Sub", "center", [value, mean]);
            string squared = Emit("Mul", "squared", [delta, delta]);
            string total = Reduce("ReduceSum", "total", squared, operation.KeepDimensions);
            var denominator = new TensorProto
            {
                Name = prefix + "denominator", DataType = (int)DataType.Double,
                DoubleData = { operation.Divisor(source.Bytes / output.Bytes) }
            };
            graph.Initializer.Add(denominator);
            string variance = Emit("Div", "variance", [total, denominator.Name]);
            Finish("Cast", operation.Kind == OperationKind.Variance ? variance : Emit("Sqrt", "std", [variance]));
            result.Attribute.Add(Integer("to", (int)DataType.Float));
            return;
        }

        string nan = Emit("IsNaN", "nan", [x]);
        string valid = Emit("Where", "valid", [nan, Zero(), x]);
        if (operation.Kind == OperationKind.NaNSum)
        {
            Finish("ReduceSum", valid);
            if (axes != null) result.Input.Add(axes);
            result.Attribute.Add(Integer("keepdims", operation.KeepDimensions ? 1 : 0));
            return;
        }
        string sum = Reduce("ReduceSum", "sum", valid, operation.KeepDimensions);
        // Keep the count integral until division, including beyond 2^24 elements.
        // A completely missing group evaluates to 0/0, as in ATen.
        string present = Cast("present", Emit("Not", "mask", [nan]), DataType.Int64);
        string count = Reduce("ReduceSum", "count", present, operation.KeepDimensions);
        Finish("Div", sum, Cast("float_count", count, DataType.Float));

        string Zero()
        {
            string zero = prefix + "zero";
            graph.Initializer.Add(new TensorProto { Name = zero, DataType = (int)DataType.Float, FloatData = { 0 } });
            return zero;
        }
        string Reduce(string op, string suffix, string input, bool keep) =>
            Emit(op, suffix, axes == null ? [input] : [input, axes], Integer("keepdims", keep ? 1 : 0));
        string Cast(string suffix, string input, DataType type) =>
            Emit("Cast", suffix, [input], Integer("to", (int)type));
        string Emit(string op, string suffix, string[] inputs, params AttributeProto[] attributes)
        {
            string name = prefix + suffix;
            graph.Node.Add(new NodeProto
            {
                Name = name, OpType = op, Input = { inputs }, Output = { name }, Attribute = { attributes }
            });
            return name;
        }
        void Finish(string op, params string[] inputs)
        {
            result.OpType = op;
            result.Input.Clear();
            result.Input.AddRange(inputs);
        }
    }
}
