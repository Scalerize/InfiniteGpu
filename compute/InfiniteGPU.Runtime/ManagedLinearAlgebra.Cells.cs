using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.MatrixFunction;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    // Projections have already gone through the same checked dynamic INT8
    // products as a stand-alone linear layer. Only the FP32 gates remain.
    internal static void CellGates(MatrixRoutine op, MatrixLayout shape, ReadOnlyMemory<byte>[] data,
        Span<byte> destination, CancellationToken token, Span<byte> pairedCell = default)
    {
        static ReadOnlySpan<float> Values(ReadOnlyMemory<byte> bytes) =>
            MemoryMarshal.Cast<byte, float>(bytes.Span);
        var left = Values(data[0]);
        var right = Values(data[1]);
        var state = Values(data[^1]);
        var output = MemoryMarshal.Cast<byte, float>(destination);
        var saved = MemoryMarshal.Cast<byte,float>(pairedCell);
        if (!saved.IsEmpty && (op.Function != LstmCell || op.Projection != 0 || saved.Length != output.Length))
            throw Invalid();
        int hidden = shape.Columns, tile = Math.Min(MatrixLayout.GateTile, hidden);
        int capacity = checked((int)(shape.Workspace / sizeof(float)));
        Span<float> scratch = capacity <= 128 ? stackalloc float[capacity] : new float[capacity];
        for (int batch = 0; batch < shape.Rows; ++batch)
        for (int start = 0; start < hidden; start += tile)
        {
            token.ThrowIfCancellationRequested();
            int n = Math.Min(tile, hidden - start);
            int i = batch * shape.Width + start, j = batch * hidden + start;
            var target = output.Slice(j, n);
            TensorPrimitives.Add(left.Slice(i, n), right.Slice(i, n), target);
            if (op.Function == ReluCell) TensorPrimitives.Max(target, 0f, target);
            else if (op.Function == TanhCell) TensorPrimitives.Tanh(target, target);
            else
            {
                var temp = scratch[..n];
                TensorPrimitives.Sigmoid(target, target);
                int candidate = i + hidden * 2;
                if (op.Function == GruCell)
                {
                    // ATen GRU order is reset, update, candidate. The reset
                    // gate applies to the whole recurrent affine term.
                    TensorPrimitives.Add(left.Slice(i + hidden, n), right.Slice(i + hidden, n), temp);
                    TensorPrimitives.Sigmoid(temp, temp);
                    var difference = scratch.Slice(tile, n);
                    TensorPrimitives.Multiply(target, right.Slice(candidate, n), target);
                    TensorPrimitives.Add(target, left.Slice(candidate, n), target);
                    TensorPrimitives.Tanh(target, target);
                    TensorPrimitives.Subtract(state.Slice(j, n), target, difference);
                    TensorPrimitives.Multiply(difference, temp, difference);
                    TensorPrimitives.Add(target, difference, target);
                }
                else
                {
                    // ATen LSTM order is input, forget, candidate, output.
                    TensorPrimitives.Add(left.Slice(candidate, n), right.Slice(candidate, n), temp);
                    TensorPrimitives.Tanh(temp, temp);
                    TensorPrimitives.Multiply(target, temp, target);
                    TensorPrimitives.Add(left.Slice(i + hidden, n), right.Slice(i + hidden, n), temp);
                    TensorPrimitives.Sigmoid(temp, temp);
                    TensorPrimitives.Multiply(temp, state.Slice(j, n), temp);
                    TensorPrimitives.Add(target, temp, target);
                    if (op.Projection == 0)
                    {
                        // Save c_t before tanh so the two projections share
                        // the input/forget gates and candidate calculation.
                        if (!saved.IsEmpty) target.CopyTo(saved.Slice(j,n));
                        TensorPrimitives.Add(left.Slice(i + 3 * hidden, n), right.Slice(i + 3 * hidden, n), temp);
                        TensorPrimitives.Sigmoid(temp, temp);
                        TensorPrimitives.Tanh(target, target);
                        TensorPrimitives.Multiply(target, temp, target);
                    }
                }
            }
        }
    }
}

