using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerFactory(GraphProto graph, NodeProto node, PortableOperation operation, TensorSpec output)
    {
        var nodes = new List<NodeProto>();
        var expression = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string name = node.Output[0];
        switch (operation)
        {
            case TensorLiteral literal:
                expression.Assign(name, "Constant", [], OnnxExpression.Value(new TensorProto
                {
                    DataType = (int)literal.Type, Dims = { literal.Dimensions },
                    RawData = Google.Protobuf.ByteString.CopyFrom(literal.Data.AsSpan())
                }));
                break;
            case ArithmeticRange range:
            {
                if (range.Type == ScalarType.Int64)
                {
                    var (first, limit, increment) = range.Integers;
                    expression.Assign(name, "Range", [expression.Long(first), expression.Long(limit), expression.Long(increment)]);
                }
                else
                {
                    var (first, limit, increment) = range.Floats;
                    string Real(float value) => expression.Constant(new TensorProto { DataType = 1, FloatData = { value } });
                    expression.Assign(name, "Range", [Real(first), Real(limit), Real(increment)]);
                }
                break;
            }
            case DenseFill fill:
            {
                var value = new TensorProto { DataType = (int)fill.Type };
                if (fill.Type == ScalarType.Float32) value.FloatData.Add(fill.Floating);
                else if (fill.Type == ScalarType.Bool) value.Int32Data.Add((int)fill.Integer);
                else value.Int64Data.Add(fill.Integer);
                if (fill.Dimensions.IsEmpty)
                    expression.Assign(name, "Constant", [], OnnxExpression.Value(value));
                else
                {
                    value.Dims.Add(1);
                    expression.Assign(name, "ConstantOfShape", [expression.Vector([.. fill.Dimensions])],
                        OnnxExpression.Value(value));
                }
                break;
            }
            case IdentityMatrix identity:
                string matrix = identity.Size is { } size
                    ? expression.Call("ConstantOfShape", [expression.Vector(size.Rows, size.Columns)])
                    : node.Input[0];
                expression.Assign(name, "EyeLike", [matrix], Integer("k", identity.Offset),
                    Integer("dtype", (long)output.Type));
                break;
            case AxisRange:
                expression.Assign(name, "Range", [expression.Long(0), expression.Long(output.Dimensions[0]),
                    expression.Long(1)]);
                break;
            case CategoryIndicator indicator:
            {
                string labels = node.Input[0], depth = expression.Long(indicator.Depth);
                string values = indicator.Policy == LabelPolicy.Strict ? expression.Vector(0, 1) : node.Input[1];
                if (indicator.Policy == LabelPolicy.IgnoreNegative)
                    labels = expression.NonNegativeLabels(labels);
                expression.Assign(name, "OneHot", [labels, depth, values], Integer("axis", indicator.Axis));
                break;
            }
            default:
                throw new InvalidDataException("Unknown tensor constructor.");
        }
        graph.Node.AddRange(nodes);
    }
}
