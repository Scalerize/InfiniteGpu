using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.SobolSequence;

namespace InfiniteGPU.Runtime;

internal static class SobolKernel
{
    internal static TensorSpec Shape(SobolSequence sequence, TensorSpec[] inputs)
    {
        if (!sequence.Accepts(inputs.Length) || inputs.Any(x => x.Type != ScalarType.Int64 || x.VariableAxis != null))
            throw Invalid();
        int dim = sequence.Dimension;
        if (sequence.Step is SobolStep.Initialize or SobolStep.Scramble)
        {
            if (inputs[0].Dimensions is not [var rows,Precision] || rows != dim ||
                sequence.Step == SobolStep.Scramble &&
                    (inputs[1].Dimensions is not [var axes,Precision,Precision] || axes != dim)) throw Invalid();
            return inputs[0];
        }
        if (inputs[0].Dimensions is not [var width] || width != dim ||
            inputs[1].Dimensions is not [var components,Precision] || components != dim) throw Invalid();
        return sequence.Step == SobolStep.Points ? new(ScalarType.Float32,[sequence.Count,dim]) : inputs[0];
    }

    internal static void Run(SobolSequence sequence, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data, TensorSpec output,
        Span<byte> result, CancellationToken token)
    {
        if (!Shape(sequence,inputs).Matches(output)) throw Invalid();
        var values = MemoryMarshal.Cast<byte,long>(data[0].Span);
        var target = MemoryMarshal.Cast<byte,long>(result);
        int dimension = sequence.Dimension;
        if (sequence.Step == SobolStep.Initialize)
        {
            // The first dimension is the binary radical inverse. For the
            // second, the primitive polynomial x+1 has initial numerator 1.
            for (int j = 0; j < Precision; ++j) target[j] = Scale >> (1+j);
            if (dimension == 2)
            {
                long v = Scale/2;
                for (int j = Precision; j < target.Length; ++j)
                {
                    target[j] = v;
                    v ^= v >> 1;
                }
            }
            return;
        }

        var table = MemoryMarshal.Cast<byte,long>(data[1].Span);
        if (values.ContainsAnyExceptInRange(0L,Scale-1L)) throw Invalid();
        if (sequence.Step == SobolStep.Scramble)
        {
            if (table.ContainsAnyExceptInRange(0L,1L)) throw Invalid();
            target.Clear();
            for (int d = 0; d < dimension; ++d)
            {
                token.ThrowIfCancellationRequested();
                int start = d*Precision;
                for (int row = 0; row < Precision; ++row)
                {
                    // A unit diagonal is implicit. Reject entries above it.
                    var bits = table.Slice((start+row)*Precision,Precision);
                    if (bits[(row+1)..].ContainsAnyExcept(0L)) throw Invalid();
                    uint mask = 1;
                    for (int col = row-1; col >= 0; --col)
                        mask |= (uint)bits[col] << (row-col);
                    int shift = Precision-1-row;
                    mask <<= shift;
                    for (int j = start; j < start+Precision; ++j)
                        target[j] |= (long)(BitOperations.PopCount((uint)values[j] & mask) & 1) << shift;
                }
            }
            return;
        }

        if (table.ContainsAnyExceptInRange(0L,Scale-1L)) throw Invalid();
        if (sequence.Step == SobolStep.Advance)
        {
            // Each changed Gray bit toggles its direction column once,
            // regardless of the distance jumped.
            static int Gray(int n) => n ^ (n >> 1);
            int toggle = Gray(sequence.Generated) ^ Gray(sequence.Generated + sequence.Count);
            values.CopyTo(target);
            while (toggle != 0)
            {
                int col = BitOperations.TrailingZeroCount((uint)toggle);
                for (int d = 0; d < dimension; ++d) target[d] ^= table[d*Precision+col];
                toggle &= toggle-1;
            }
            return;
        }

        Span<long> point = stackalloc long[dimension];
        values.CopyTo(point);
        var samples = MemoryMarshal.Cast<byte,float>(result);
        for (int i = 0; i < sequence.Count; ++i)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            int col = BitOperations.TrailingZeroCount((uint)(sequence.Generated+i+1));
            for (int d = 0; d < dimension; ++d) samples[i*dimension+d] = point[d] ^= table[d*Precision+col];
        }
        // Normalize contiguous rows in slabs. The reciprocal is an exact power of two.
        for (int start = 0; start < samples.Length; start += 16384)
        {
            token.ThrowIfCancellationRequested();
            var slab = samples.Slice(start,Math.Min(16384,samples.Length-start));
            TensorPrimitives.Multiply(slab,1f/Scale,slab);
        }
    }

    private static InvalidDataException Invalid() => new("Invalid Sobol state, direction table or scrambling matrix.");
}
