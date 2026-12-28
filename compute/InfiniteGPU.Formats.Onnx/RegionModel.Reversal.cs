using InfiniteGPU.Compute.Operators;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    // TensorRegion validates every length against this concrete frame before exposing
    // Int32 indices. Flatten the first two axes only. Gather restores both and all trailing axes.
    private static void LowerReversal(GraphProto graph, NodeProto node, SequenceReversal operation,
        ReadOnlySpan<long> dimensions, IOnnxNames names, CancellationToken token)
    {
        int frames = checked((int)dimensions[operation.TimeAxis]);
        int batch = checked((int)dimensions[operation.BatchAxis]);
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, names, nodes);
        string time = Indices(frames, operation.BatchFirst);
        string sample = Indices(batch, !operation.BatchFirst);
        string lengths = expr.Cast(node.Input[1], (int)ScalarType.Int32);
        if (operation.BatchFirst)
            lengths = expr.Call("Reshape", [lengths, expr.Vector(batch, 1)]);
        string end = expr.Call("Sub", [lengths, Integer32(1)]);
        string prefix = expr.Call("Sub", [end, time]);
        string reversed = expr.Call("Where", [expr.Call("Less", [time, lengths]), prefix, time]);
        string row = operation.BatchFirst ? sample : reversed;
        string column = operation.BatchFirst ? reversed : sample;
        string offsets = expr.Call("Mul", [row, Integer32(operation.BatchFirst ? frames : batch)]);
        string positions = expr.Call("Add", [offsets, column]);
        var shape = dimensions[1..].ToArray();
        shape[0] = checked(frames * batch);
        string flat = expr.Call("Reshape", [node.Input[0], expr.Vector(shape)]);
        expr.Assign(node.Output[0], "Gather", [flat, positions]);
        graph.Node.AddRange(nodes);

        string Integer32(int value) => expr.Constant(new TensorProto
        {
            DataType = (int)ScalarType.Int32, Int32Data = { value }
        });

        string Indices(int count, bool last)
        {
            var value = new TensorProto
            {
                DataType = (int)ScalarType.Int32, Dims = { last ? 1 : count, last ? count : 1 }
            };
            for (int i = 0; i < count; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                value.Int32Data.Add(i);
            }
            return expr.Constant(value);
        }
    }
}
