using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class SegmentProbe
{
    internal static bool Supports(OperationKind kind) =>
        kind is OperationKind.SegmentReduction or OperationKind.SegmentGradient or OperationKind.EmbeddingRenorm;

    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        if (kind.Operation == OperationKind.EmbeddingRenorm)
            return new([new(ScalarType.Float32, [side, 2]), new(ScalarType.Int64, [3])],
                [new(new EmbeddingRenorm(2.5), [0, 1])], [2], 1 << 20);
        var data = new TensorSpec(ScalarType.Float32, [2, side]);
        var lengths = new TensorSpec(ScalarType.Int64, [1]);
        var reduced = new TensorSpec(ScalarType.Float32, [1, side]);
        var op = new SegmentReduction(kind.SegmentMethod, gradient: kind.Operation == OperationKind.SegmentGradient);
        TensorSpec[] inputs = op.Gradient ? [reduced, reduced, data, lengths] : [data, lengths];
        return new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        byte[][] inputs = program.Values.Take(program.InputCount).Select(p => new byte[p.Bytes]).ToArray();
        byte[] expected = new byte[program.Values[^1].Bytes];
        var target = MemoryMarshal.Cast<byte, float>(expected);
        var indices = MemoryMarshal.Cast<byte, long>(inputs[^1]);
        var data = MemoryMarshal.Cast<byte, float>(inputs[^2]);
        if (program.Steps[0].Operation is EmbeddingRenorm)
        {
            for (int i = 0; i < data.Length; i += 2)
            {
                data[i] = 3;
                data[i + 1] = 4;
            }
            data.CopyTo(target);
            int last = data.Length / 2 - 1;
            indices[0] = indices[1] = (seed & 1) == 0 ? 0 : last;
            indices[2] = last;
            foreach (long index in indices)
            {
                target[(int)index * 2] = 1.5f;
                target[(int)index * 2 + 1] = 2;
            }
            return (inputs, expected);
        }

        indices[0] = 2;
        int n = data.Length / 2;
        data[..n].Fill(1);
        data[n..].Fill(2);
        var op = (SegmentReduction)program.Steps[0].Operation;
        (float value, float left, float right) = op.Method switch
        {
            SegmentMethod.Sum => (3f, 2f, 2f),
            SegmentMethod.Mean => (1.5f, 1f, 1f),
            SegmentMethod.Maximum => (2f, 0f, 2f),
            SegmentMethod.Minimum => (1f, 2f, 0f),
            SegmentMethod.Product => (2f, 4f, 2f),
            _ => throw new InvalidDataException("Unknown segment probe.")
        };
        if (op.Gradient)
        {
            MemoryMarshal.Cast<byte, float>(inputs[0]).Fill(2);
            MemoryMarshal.Cast<byte, float>(inputs[1]).Fill(value);
            target[..n].Fill(left);
            target[n..].Fill(right);
        }
        else target.Fill(value);
        return (inputs, expected);
    }
}
