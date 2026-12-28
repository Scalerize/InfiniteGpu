using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Recognize the value semantics of the zero-prefix correction across serialization.
/// No node name, model metadata or provider hint is trusted as evidence.</summary>
internal static class SequenceGuard
{
    internal static HashSet<NodeProto>? Find(GraphProto graph, CancellationToken token,
        Action<string>? keepLocal = null)
    {
        if (!graph.Node.Any(n => n is { Domain: "" or "ai.onnx", OpType: "ReverseSequence" })) return null;
        var producers = new Dictionary<string, NodeProto>(StringComparer.Ordinal);
        HashSet<NodeProto>? found = null;
        foreach (var node in graph.Node)
        {
            token.ThrowIfCancellationRequested();
            if (node is { Domain: "" or "ai.onnx", OpType: "ReverseSequence", Input: [_, var length] } &&
                producers.GetValueOrDefault(length) is { OpType: "Where", Input: [var test, var one, var data] } &&
                producers.GetValueOrDefault(test) is { OpType: "Equal", Input: [var input, var zero] } &&
                input == data && Scalar(zero, 0) && Scalar(one, 1))
            {
                (found ??= new(ReferenceEqualityComparer.Instance)).Add(node);
                keepLocal?.Invoke(zero);
                keepLocal?.Invoke(test);
                keepLocal?.Invoke(one);
                keepLocal?.Invoke(length);
            }
            if (node is { Domain: "" or "ai.onnx", Output: [var output], OpType: "Equal" or "Constant" or "Where" })
                producers.TryAdd(output, node);
        }
        return found;

        bool Scalar(string name, long value) => producers.GetValueOrDefault(name) is
        {
            OpType: "Constant", Input.Count: 0,
            Attribute: [{ Name: "value", Type: AttributeProto.Types.AttributeType.Tensor,
                T: { DataType: 7, Dims.Count: 0, Int64Data: [var number], RawData.Length: 0 } }]
        } && number == value;
    }
}
