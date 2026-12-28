using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.Onnx.Training;

internal abstract partial class ReverseGraph
{
    private void ProductBackward(string x, string w, string dy, Action<int, string, bool> send)
    {
        int left = Rank(x), right = Rank(w);
        var ranks = new MatMulRanks(left, right);
        if (ranks.LeftVector || ranks.RightVector)
        {
            // Restore the axes suppressed by forward MatMul, including both for a dot product.
            long[] axes = ranks.LeftVector && ranks.RightVector ? [0, 1] :
                [ranks.LeftVector ? ranks.RowAxis : ranks.ColumnAxis];
            dy = Emit("Unsqueeze", dy, Integers(axes));
        }

        if (_active.Contains(x))
        {
            string operand = ranks.RightVector ? Emit("Unsqueeze", w, Integers(0)) : Transpose(w, right);
            string dx = Emit("MatMul", dy, operand);
            Write(0, dx, x, ranks.LeftVector, ranks.RowAxis);
        }
        if (_active.Contains(w))
        {
            string operand = ranks.LeftVector ? Emit("Unsqueeze", x, Integers(1)) : Transpose(x, left);
            string dw = Emit("MatMul", operand, dy);
            Write(1, dw, w, ranks.RightVector, ranks.ColumnAxis);
        }

        // A broadcast matrix gradient still has the full batch rank. Only remove
        // the synthetic singleton for the operand which was originally a vector.
        void Write(int index, string gradient, string target, bool vector, int axis)
        {
            if (vector) gradient = Emit("Squeeze", gradient, Integers(axis));
            send(index, Unbroadcast(gradient, target, ranks.Promoted - (vector ? 1 : 0)), false);
        }
    }
}
