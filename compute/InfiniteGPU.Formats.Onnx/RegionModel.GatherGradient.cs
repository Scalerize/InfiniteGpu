using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerGatherGradient(GraphProto graph, NodeProto node, GatherAdjoint op,
        TensorSpec gradient, TensorSpec indices, TensorSpec destination)
    {
        string updates = node.Input[0], coordinates = node.Input[op.Indices];
        int rank = destination.Dimensions.Length;
        int axis = op.Dimension(rank);
        string zeros = Emit("ConstantOfShape", "zeros", Vector("shape", destination.Dimensions));
        node.Attribute.Add(Add());
        if (op.Embedding)
        {
            string positions = coordinates;
            string trailing = Vector("trailing", [-1]);
            coordinates = Emit("Unsqueeze", "coordinates", positions, trailing);
            if (op.ScaleByFrequency)
            {
                string baseCounts = Emit("ConstantOfShape", "counts_base", Vector("rows", [destination.Dimensions[0]]));
                string ones = Emit("ConstantOfShape", "ones", Vector("tokens", indices.Dimensions));
                graph.Node[^1].Attribute.Add(new AttributeProto { Name = "value",
                    Type = AttributeProto.Types.AttributeType.Tensor,
                    T = new TensorProto { DataType = (int)ScalarType.Float32, Dims = { 1 }, FloatData = { 1 } } });
                string counts = Emit("ScatterND", "counts", baseCounts, coordinates, ones);
                graph.Node[^1].Attribute.Add(Add());
                string frequencies = Emit("Gather", "frequencies", counts, positions);
                string weights = Emit("Reciprocal", "weights", frequencies);
                string scale = Emit("Unsqueeze", "scale", weights, trailing);
                updates = Emit("Mul", "weighted", updates, scale);
            }
            if (op.PaddingIndex >= 0)
            {
                string pad = node.Name + "_padding", zero = node.Name + "_zero";
                graph.Initializer.Add(new TensorProto { Name = pad, DataType = (int)ScalarType.Int64,
                    Int64Data = { op.PaddingIndex } });
                graph.Initializer.Add(new TensorProto { Name = zero, DataType = (int)ScalarType.Float32,
                    FloatData = { 0 } });
                // Multiplying by zero would leak NaNs from ignored tokens.
                string ignored = Emit("Equal", "ignored", coordinates, pad);
                updates = Emit("Where", "masked", ignored, zero, updates);
            }
            node.OpType = "ScatterND";
        }
        else
        {
            if (op.Kind == OperationKind.GatherGradient)
            {
                var shape = Enumerable.Repeat(1L, rank).ToArray();
                shape[axis] = indices.Dimensions[0];
                string aligned = Emit("Reshape", "aligned", coordinates, Vector("axis_shape", shape));
                coordinates = Emit("Expand", "expanded", aligned, Vector("window", gradient.Dimensions));
            }
            node.OpType = "ScatterElements";
            node.Attribute.Add(Integer("axis", axis));
        }
        node.Input.Clear();
        node.Input.AddRange([zeros, coordinates, updates]);

        static AttributeProto Add() => new() { Name = "reduction", Type = AttributeProto.Types.AttributeType.String,
            S = ByteString.CopyFromUtf8("add") };

        string Vector(string suffix, IEnumerable<long> values)
        {
            var value = new TensorProto { Name = node.Name + "_" + suffix, DataType = (int)ScalarType.Int64 };
            value.Int64Data.AddRange(values);
            value.Dims.Add(value.Int64Data.Count);
            graph.Initializer.Add(value);
            return value.Name;
        }

        string Emit(string operation, string suffix, params string[] operands)
        {
            string name = node.Name + "_" + suffix;
            graph.Node.Add(new NodeProto { OpType = operation, Name = name, Input = { operands }, Output = { name } });
            return name;
        }
    }
}
