using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedArithmetic
{
    internal static TensorSpec ComponentsShape(FloatDecomposition operation, TensorSpec input)
    {
        if (input.Type != ScalarType.Float32) throw Incompatible();
        return operation.Exponent ? new(ScalarType.Int32, input.Dimensions.AsSpan()) : input;
    }

    // Work on the encoding so that denormal-flush settings on a backend cannot
    // change the mantissa. Preserve signed zero, infinity and NaN payloads.
    internal static void Decompose(ReadOnlySpan<int> values, Span<int> output, bool exponent, CancellationToken token,
        bool ucrt = false)
    {
        token.ThrowIfCancellationRequested();
        if (values.Length != output.Length) throw Incompatible();
        const int mantissaMask = (1 << 23) - 1;
        const int signAndFraction = int.MinValue | mantissaMask;
        int i = 0;
        if (Vector.IsHardwareAccelerated && values.Length >= Vector<int>.Count)
        {
            var fieldMask = new Vector<int>(255);
            var bias = new Vector<int>(126);
            var prefix = new Vector<int>(126 << 23);
            var fractions = new Vector<int>(signAndFraction);
            for (; i <= values.Length - Vector<int>.Count; i += Vector<int>.Count)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var bits = new Vector<int>(values[i..]);
                var field = (bits >>> 23) & fieldMask;
                var regular = Vector.GreaterThan(field, Vector<int>.Zero) & Vector.LessThan(field, fieldMask);
                var converted = exponent ? field - bias : (bits & fractions) | prefix;
                var special = !exponent ? bits : ucrt ? Vector.Equals(field, fieldMask) : Vector<int>.Zero;
                Vector.ConditionalSelect(regular, converted, special).CopyTo(output[i..]);
                if (!Vector.EqualsAny(field, Vector<int>.Zero)) continue;
                for (int j = 0; j < Vector<int>.Count; ++j)
                    if (field[j] == 0 && (bits[j] & mantissaMask) != 0)
                        output[i + j] = Subnormal(bits[j], exponent);
            }
        }
        for (; i < values.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            int bits = values[i], field = bits >>> 23 & 255;
            output[i] = field switch
            {
                0 when (bits & mantissaMask) != 0 => Subnormal(bits, exponent),
                255 when exponent && ucrt => -1,
                0 or 255 => exponent ? 0 : bits,
                _ => exponent ? field - 126 : (bits & signAndFraction) | 126 << 23
            };
        }

        static int Subnormal(int bits, bool exponent)
        {
            int trailing = bits & mantissaMask;
            int first = BitOperations.Log2((uint)trailing);
            return exponent ? first - 148 :
                (bits & int.MinValue) | (126 << 23) | ((trailing << (23 - first)) & mantissaMask);
        }
    }

    internal static void ExpandRuns(TensorRepeats operation, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        TensorSpec output, Span<byte> result, CancellationToken token)
    {
        var layout = new RepeatLayout(operation, inputs);
        if (!output.Matches(layout.Output)) throw Incompatible();
        var counts = MemoryMarshal.Cast<byte, long>(data[^1].Span);
        layout.Check(counts, token);
        if (operation.Indices)
        {
            var indices = MemoryMarshal.Cast<byte, long>(result);
            int next = 0;
            for (int i = 0; i < counts.Length; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                int count = (int)counts[i];
                indices.Slice(next, count).Fill(i);
                next += count;
            }
            return;
        }
        var values = MemoryMarshal.Cast<byte, float>(data[0].Span);
        var destination = MemoryMarshal.Cast<byte, float>(result);
        int target = 0;
        for (int p = 0; p < values.Length; p += layout.Stride)
        {
            token.ThrowIfCancellationRequested();
            int count = (int)counts[counts.Length == 1 ? 0 : p / layout.Stride % layout.Extent];
            if (count == 0) continue;
            int length = count * layout.Stride;
            var block = destination.Slice(target, length);
            if (layout.Stride == 1) block.Fill(values[p]);
            else
            {
                values.Slice(p, layout.Stride).CopyTo(block);
                for (int written = layout.Stride; written < length;)
                {
                    token.ThrowIfCancellationRequested();
                    int chunk = Math.Min(written, length - written);
                    block[..chunk].CopyTo(block[written..]);
                    written += chunk;
                }
            }
            target += length;
        }
    }
}

internal readonly struct RepeatLayout
{
    internal int Extent { get; }
    internal int Stride { get; }
    internal TensorSpec Output { get; }
    internal long Work { get; }
    private long OutputSize { get; }

    internal RepeatLayout(TensorRepeats operation, TensorSpec[] inputs)
    {
        if (!operation.Accepts(inputs.Length) || inputs[^1].Type != ScalarType.Int64 ||
            inputs[^1].Dimensions.Length > 1 || operation.Indices && inputs[^1].Dimensions.Length != 1)
            throw Invalid();
        OutputSize = operation.OutputSize;
        int entries = inputs[^1].Bytes / sizeof(long);
        if (operation.Indices)
        {
            Extent = entries;
            Stride = 1;
            Output = new(ScalarType.Int64, [operation.OutputSize]);
            Work = 2L * entries + operation.OutputSize;
            return;
        }
        if (inputs[0].Type != ScalarType.Float32) throw Invalid();
        var shape = inputs[0].Dimensions;
        int stride = 1;
        if (operation.Axis is long axis)
        {
            if (axis < 0) axis += shape.Length;
            if ((ulong)axis >= (ulong)shape.Length) throw Invalid();
            Extent = (int)shape[(int)axis];
            for (int d = (int)axis + 1; d < shape.Length; ++d) stride *= (int)shape[d];
            Output = new(ScalarType.Float32, shape.SetItem((int)axis, operation.OutputSize).AsSpan());
        }
        else
        {
            Extent = inputs[0].Bytes / sizeof(float);
            Output = new(ScalarType.Float32, [operation.OutputSize]);
        }
        if (entries != 1 && entries != Extent) throw Invalid();
        Stride = stride;
        Work = entries + (long)inputs[0].Bytes / sizeof(float) + Output.Bytes / sizeof(float);
    }

    internal void Check(ReadOnlySpan<long> counts, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (counts.Length != Extent && counts.Length != 1) throw Invalid();
        long remaining = OutputSize;
        for (int i = 0; i < counts.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            long count = counts[i];
            if ((ulong)count > (ulong)remaining) throw Invalid();
            remaining -= count * (counts.Length == 1 ? Extent : 1);
        }
        if (remaining != 0) throw Invalid();
    }

    private static InvalidDataException Invalid() =>
        new("Repeat counts must be nonnegative and total the declared length along the selected dimension.");
}
