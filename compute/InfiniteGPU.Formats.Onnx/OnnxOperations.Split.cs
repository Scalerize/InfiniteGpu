using InfiniteGPU.Compute.Operators;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    /// <summary>One axis interval, shared by raw graph shape inference and dense slice projections.</summary>
    public static TensorSection SplitPart(long extent, int count, int index, long? outputs, long[]? lengths)
    {
        if ((uint)index >= count || outputs.HasValue && (outputs != count || lengths != null))
            throw new InvalidDataException("Incompatible Split output count.");
        var part = lengths != null ? TensorSection.Sizes(extent, lengths, index) :
            outputs.HasValue ? TensorSection.Chunks(extent, count, index) :
            TensorSection.Sections(extent, count, index, equal: true);
        if (part.Count != count) throw new InvalidDataException("Split does not cover the declared outputs.");
        return part;
    }

    private static SliceOperation? SplitCall(NodeProto node, long opset, int rank, TensorProto? parameter,
        ReadOnlySpan<long> shape, int output)
    {
        if (rank is < 1 or > 32 || shape.Length != rank || node.Output.Count is < 1 or > 1024 ||
            node.Output.Any(string.IsNullOrEmpty) || node.Input.Count is < 1 or > 2 ||
            node.Input[0].Length == 0 || (uint)output >= node.Output.Count) return null;
        long[]? lengths = null;
        long? total = null;
        if (opset < 13)
        {
            if (node.Input.Count != 1 || parameter != null || !Accepts(node, "axis", "split")) return null;
            lengths = node.Attribute.FirstOrDefault(a => a.Name == "split")?.Ints.ToArray();
        }
        else
        {
            if (!(opset < 18 ? Accepts(node, "axis") : Accepts(node, "axis", "num_outputs"))) return null;
            total = node.Attribute.FirstOrDefault(a => a.Name == "num_outputs")?.I;
            if (node.Input is [_, { Length: > 0 }])
            {
                if (parameter == null || parameter.DataType != (int)TensorProto.Types.DataType.Int64 ||
                    IndexVector(parameter, node.Output.Count) is not { } sizes) return null;
                lengths = sizes;
            }
            else if (parameter != null || opset >= 18 && !total.HasValue) return null;
        }
        long axis = Integer(node, "axis", 0);
        if (axis < -rank || axis >= rank) return null;
        if (axis < 0) axis += rank;
        try
        {
            var part = SplitPart(shape[(int)axis], node.Output.Count, output, total, lengths);
            return part.Select(rank, axis);
        }
        catch (InvalidDataException) { return null; }
    }
}
