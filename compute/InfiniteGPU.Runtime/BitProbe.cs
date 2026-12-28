using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class BitProbe
{
    internal static IEnumerable<ProbeKind> Cases(OperationKind op)
    {
        if (op == OperationKind.BitCast)
        {
            var types = Enum.GetValues<ScalarType>().Where(TensorBitCast.Supports).ToArray();
            foreach (var target in types)
            {
                var cast = new TensorBitCast(target);
                foreach (var source in types)
                    if (cast.CanRead(source)) yield return new(op, source, target);
            }
            yield break;
        }
        if (op == OperationKind.BitShift)
        {
            foreach (var type in new[] { ScalarType.UInt8, ScalarType.Int64 })
            {
                yield return new(op, type);
                yield return new(op, type) { RightShift = true };
            }
            yield break;
        }
        foreach (var type in new[] { ScalarType.UInt8, ScalarType.Int8, ScalarType.Int32, ScalarType.Int64 })
            yield return new(op, type);
    }

    internal static TensorRegion Build(ProbeKind key, int side)
    {
        if (key.Operation == OperationKind.BitCast)
        {
            long[] shape = key.Type == ScalarType.Float64 || key.Output == ScalarType.Float64
                ? [(long)side * side] : [side, side];
            return new([new(key.Type, shape)], [new(new TensorBitCast(key.Output), [0])], [1], 2 << 20);
        }
        var op = new BitTransform(key.Operation, key.RightShift,
            key.Operation == OperationKind.BitShift && key.Type == ScalarType.Int64);
        var data = new TensorSpec(key.Type, [side, side]);
        return op.Accepts(1)
            ? new([data], [new(op, [0])], [1], 2 << 20)
            : new([data, data], [new(op, [0, 1])], [2], 2 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed, int side)
    {
        var spec = program.Values[0];
        int width = spec.Bytes / (side * side);
        if (program.Steps[0].Operation is TensorBitCast)
        {
            byte[] data = new byte[spec.Bytes];
            // Generate finite lanes. A nonzero sign bit and fractional values distinguish
            // bitwise reinterpretation from all numerical cast implementations.
            if (width == 1)
            {
                int mask = spec.Type == ScalarType.Bool ? 1 : 255;
                for (int i = 0; i < data.Length; ++i) data[i] = (byte)((i * 139 + seed) & mask);
            }
            else
            {
                var lanes = MemoryMarshal.Cast<byte, float>(data);
                for (int i = 0; i < lanes.Length; ++i) lanes[i] = ((i + seed) % 17 - 8) * .125f;
            }
            return ([data], [.. data]);
        }
        var op = (BitTransform)program.Steps[0].Operation;
        byte[] left = new byte[spec.Bytes], right = new byte[spec.Bytes], expected = new byte[spec.Bytes];
        for (int i = 0; i < side * side; i++)
        {
            long x = unchecked((i * 13L + seed) * -6812791747204267119L);
            long y = op.Kind == OperationKind.BitShift
                ? (uint)(i + seed) % (width * 8)
                : unchecked((i * 67L - seed) * 389735802130598713L);
            if (width == 1) x = unchecked((byte)x);
            long result = op.Kind switch
            {
                OperationKind.BitwiseNot => ~x,
                OperationKind.BitwiseAnd => x & y,
                OperationKind.BitwiseOr => x | y,
                OperationKind.BitwiseXor => x ^ y,
                OperationKind.BitShift => op.ShiftRight ? x >> (int)y : x << (int)y,
                _ => throw new InvalidDataException()
            };
            Store(left, i, x);
            Store(right, i, y);
            Store(expected, i, result);
        }
        return (program.InputCount == 1 ? [left] : [left, right], expected);

        void Store(byte[] target, int index, long value)
        {
            switch (width)
            {
                case 1: target[index] = unchecked((byte)value); break;
                case 4: MemoryMarshal.Cast<byte, int>(target)[index] = unchecked((int)value); break;
                case 8: MemoryMarshal.Cast<byte, long>(target)[index] = value; break;
                default: throw new InvalidDataException();
            }
        }
    }
}
