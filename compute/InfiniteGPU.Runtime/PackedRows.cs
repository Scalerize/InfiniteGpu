using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.PackedAction;

namespace InfiniteGPU.Runtime;

/// <summary>Evaluate sorted variable-length sequences and stable row selection.
/// The same validation is applied at binding, execution and receipt.</summary>
public static class PackedRows
{
    internal static TensorSpec Shape(PackedSequence op, TensorSpec[] inputs)
    {
        if (inputs.Length != 2 || inputs[0].Type != ScalarType.Float32 ||
            inputs[0].VariableAxis.HasValue || inputs[1].VariableAxis.HasValue) throw Invalid();
        var shape = inputs[0].Dimensions;
        int control = op.Packs || op.Prunes ? op.Batch : op.Steps;
        if (inputs[1].Dimensions is not [var count] || count != control ||
            inputs[1].Type != (op.Prunes ? ScalarType.Bool : ScalarType.Int64)) throw Invalid();
        if (op.Packs)
        {
            if (shape.Length != 3 || shape[op.BatchFirst ? 0 : 1] != op.Batch ||
                shape[op.BatchFirst ? 1 : 0] != op.Time) throw Invalid();
        }
        else if (shape.Length != 2 || shape[0] != (op.Prunes ? op.Batch : op.Rows)) throw Invalid();
        if (op.Metadata) return new(ScalarType.Int64, [op.Packs ? op.Steps : op.Batch]);
        return op.Packs || op.Prunes
            ? new(ScalarType.Float32, [op.Rows, shape[^1]])
            : new(ScalarType.Float32, [op.Time, op.Batch, shape[^1]]);
    }

    public static PackedSequence Describe(PackedAction action, TensorSpec data, ReadOnlySpan<byte> control,
        bool batchFirst, int time, float padding, CancellationToken token)
    {
        if (action is Prune or RowMap)
        {
            int kept = 0;
            for (int i = 0; i < control.Length; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                if (control[i] > 1) throw Invalid();
                kept += control[i];
            }
            return new(action, control.Length, kept, 1, 1);
        }
        if (control.IsEmpty || control.Length % sizeof(long) != 0) throw Invalid();
        var axis = MemoryMarshal.Cast<byte, long>(control);
        if (axis[0] is < 1 or > int.MaxValue) throw Invalid();
        int high = (int)axis[0];
        int rows = ValidateAxis(axis, high, token);
        if (action is Data or BatchSizes)
        {
            if (data.Dimensions.Length != 3) throw Invalid();
            return new(action, axis.Length, rows, (int)data.Dimensions[batchFirst ? 1 : 0], high, batchFirst);
        }
        return new(action, high, rows, time > 0 ? time : axis.Length, axis.Length, batchFirst, padding);
    }

    private static int ValidateAxis(ReadOnlySpan<long> axis, int maximum, CancellationToken token)
    {
        if (axis.IsEmpty || axis[0] != maximum) throw Invalid();
        long rows = 0, prior = maximum;
        for (int i = 0; i < axis.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            long size = axis[i];
            if (size < 1 || size > prior || (rows += size) > int.MaxValue) throw Invalid();
            prior = size;
        }
        return (int)rows;
    }

    public static void CheckMetadata(PackedSequence op, ReadOnlySpan<byte> control, ReadOnlySpan<long> result)
    {
        if (!op.Metadata || result.Length != (op.Packs ? op.Steps : op.Batch)) throw Invalid();
        Metadata(op, control, default, result, default);
    }

    private static void Metadata(PackedSequence op, ReadOnlySpan<byte> control, Span<long> output,
        ReadOnlySpan<long> expected, CancellationToken token)
    {
        if (op.Prunes && control.Length != op.Batch ||
            !op.Prunes && control.Length != (op.Packs ? op.Batch : op.Steps) * sizeof(long)) throw Invalid();
        var axis = op.Prunes ? default : MemoryMarshal.Cast<byte, long>(control);
        int active = axis.Length, row = 0;
        int length = op.Packs ? op.Steps : op.Batch;
        if (!op.Prunes && ValidateAxis(axis, length, token) != op.Rows) throw Invalid();
        for (int i = 0; i < length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            int value;
            if (op.Prunes)
                value = control[i] switch { 0 => -1, 1 => row++, _ => throw Invalid() };
            else
            {
                while (active > 0 && axis[active - 1] <= i) --active;
                value = active;
            }
            if (!output.IsEmpty) output[i] = value;
            else if (expected[i] != value) throw Invalid();
        }
        if (op.Prunes && row != op.Rows) throw Invalid();
    }

    internal static void Run(PackedSequence op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        TensorSpec output, Span<byte> result, CancellationToken token)
    {
        if (!Shape(op, inputs).Matches(output)) throw Invalid();
        var control = data[1].Span;
        if (op.Metadata)
        {
            Metadata(op, control, MemoryMarshal.Cast<byte, long>(result), default, token);
            return;
        }

        int width = checked((int)inputs[0].Dimensions[^1] * sizeof(float));
        var input = data[0].Span;
        int row = 0;
        if (op.Prunes)
        {
            // Copy complete runs of retained rows, including the SIMD tail.
            for (int i = 0; i < control.Length;)
            {
                token.ThrowIfCancellationRequested();
                if (control[i] == 0) { ++i; continue; }
                int start = i;
                while (i < control.Length && control[i] == 1 && i - start < 4096) ++i;
                int count = i - start;
                if (count == 0 || count > op.Rows - row) throw Invalid();
                Copy(input.Slice(start * width, count * width), result[(row * width)..], token);
                row += count;
            }
        }
        else
        {
            var axis = MemoryMarshal.Cast<byte, long>(control);
            if (ValidateAxis(axis, op.Packs ? op.Steps : op.Batch, token) != op.Rows) throw Invalid();
            int active = op.Batch;
            for (int t = 0; t < op.Time; ++t)
            {
                token.ThrowIfCancellationRequested();
                if (op.Packs)
                {
                    if (t >= op.Steps) break;
                    while (active > 0 && axis[active - 1] <= t) --active;
                    if (op.BatchFirst)
                    {
                        for (int b = 0; b < active; ++b)
                            Copy(input.Slice((b * op.Time + t) * width, width), result[((row + b) * width)..], token);
                    }
                    else Copy(input.Slice(t * op.Batch * width, active * width), result[(row * width)..], token);
                }
                else
                {
                    active = t < op.Steps ? (int)axis[t] : 0;
                    var frame = result.Slice(t * op.Batch * width, op.Batch * width);
                    Copy(input.Slice(row * width, active * width), frame, token);
                    var fill = MemoryMarshal.Cast<byte, float>(frame[(active * width)..]);
                    while (!fill.IsEmpty)
                    {
                        token.ThrowIfCancellationRequested();
                        int span = Math.Min(16384, fill.Length);
                        fill[..span].Fill(op.Padding);
                        fill = fill[span..];
                    }
                }
                row += active;
            }
        }
        if (row != op.Rows) throw Invalid();
    }

    private static void Copy(ReadOnlySpan<byte> from, Span<byte> to, CancellationToken token)
    {
        while (!from.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int part = Math.Min(65536, from.Length);
            from[..part].CopyTo(to);
            from = from[part..];
            to = to[part..];
        }
    }

    private static InvalidDataException Invalid() => new("Invalid packed rows or index projection.");
}
