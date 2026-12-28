using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerExtremum(GraphProto graph, NodeProto result, ExtremumValue value, int rank,
        string? pairedPosition)
    {
        string prefix = result.Name + "_extremum_";
        string position = pairedPosition ?? prefix + "position";
        var index = new NodeProto
        {
            Name = prefix + "index", OpType = value.Positions.Kind.ToString(),
            Input = { result.Input[0] }, Output = { position }
        };
        var source = LowerIndex(graph, index, value.Positions, rank);
        graph.Node.Add(index);
        if (value.Positions.Axis is not long axis)
        {
            result.OpType = "Gather";
            result.Input[0] = source;
            result.Input.Add(position);
            return;
        }
        if (value.Positions.KeepDimensions)
        {
            result.OpType = "GatherElements";
            result.Input.Add(position);
            result.Attribute.Add(Integer("axis", axis));
            return;
        }

        var axes = new TensorProto
        {
            Name = prefix + "axis", DataType = (int)ScalarType.Int64, Dims = { 1 }, Int64Data = { axis }
        };
        graph.Initializer.Add(axes);
        string expanded = prefix + "expanded", gathered = prefix + "gathered";
        graph.Node.Add(new NodeProto
        {
            Name = expanded, OpType = "Unsqueeze", Input = { position, axes.Name }, Output = { expanded }
        });
        graph.Node.Add(new NodeProto
        {
            Name = gathered, OpType = "GatherElements", Input = { source, expanded }, Output = { gathered },
            Attribute = { Integer("axis", axis) }
        });
        result.OpType = "Squeeze";
        result.Input[0] = gathered;
        result.Input.Add(axes.Name);
    }

    // Return the input as used by the index operator, which can be a flattened view.
    private static string LowerIndex(GraphProto graph, NodeProto result, IndexReduction reduction, int rank)
    {
        string prefix = result.Name + "_index_";
        string source = result.Input[0];
        string Constant(string name, params long[] values)
        {
            var tensor = new TensorProto
            {
                Name = prefix + name, DataType = (int)ScalarType.Int64, Dims = { values.Length }, Int64Data = { values }
            };
            graph.Initializer.Add(tensor);
            return tensor.Name;
        }
        string Emit(string operation, string name, string[] inputs, params AttributeProto[] attributes)
        {
            string tensor = prefix + name;
            graph.Node.Add(new NodeProto
            {
                OpType = operation, Name = tensor, Input = { inputs }, Output = { tensor }, Attribute = { attributes }
            });
            return tensor;
        }

        long axis = reduction.Axis ?? 0;
        bool keep = reduction.Axis.HasValue && reduction.KeepDimensions;
        var dimension = Integer("axis", axis);
        var retained = Integer("keepdims", keep ? 1 : 0);
        var last = Integer("select_last_index", reduction.SelectLast ? 1 : 0);
        if (!reduction.Axis.HasValue) source = Emit("Reshape", "flat", [source, Constant("length", -1)]);
        bool restore = reduction.Axis == null && reduction.KeepDimensions && rank != 0;
        if (!restore && !reduction.PreferNaN)
        {
            result.Input[0] = source;
            result.Attribute.AddRange([dimension, retained, last]);
            return source;
        }

        string value = Emit(result.OpType, "position", [source], dimension, retained, last);
        if (reduction.PreferNaN)
        {
            string nan = Emit("IsNaN", "isnan", [source]);
            string mask = Emit("Cast", "mask", [nan], Integer("to", (int)ScalarType.Float32));
            string position = Emit("ArgMax", "first_nan", [mask], dimension, retained, last);
            string any = Emit("ReduceMax", "any", [mask, Constant("axis", axis)], retained);
            string condition = Emit("Cast", "test", [any], Integer("to", (int)ScalarType.Bool));
            if (!restore)
            {
                result.OpType = "Where";
                result.Input.Clear();
                result.Input.AddRange([condition, position, value]);
                return source;
            }
            value = Emit("Where", "chosen", [condition, position, value]);
        }

        result.OpType = "Reshape";
        result.Input.Clear();
        result.Input.Add(value);
        result.Input.Add(Constant("shape", Enumerable.Repeat(1L, rank).ToArray()));
        return source;
    }
}
