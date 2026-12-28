using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class ControlProbe
{
    internal static TensorRegion Build(OperationKind kind, int side)
    {
        const int budget = 1 << 20;
        var vector = new TensorSpec(ScalarType.Float32, [side]);
        var boolean = new TensorSpec(ScalarType.Bool, []);
        var identity = new TensorOperation(OperationKind.Identity);
        var add = new TensorOperation(OperationKind.Add);
        switch (kind)
        {
            case OperationKind.If:
                var yes = new TensorRegion([vector], [new(new TensorOperation(OperationKind.Neg), [0])], [1], budget);
                var no = new TensorRegion([vector], [new(identity, [0])], [1], budget);
                return new([boolean, vector], [new(ControlFlow.Choice(yes, no), [0, 1, 1])], [2], budget);
            case OperationKind.Loop:
                var repeat = new TensorRegion([new(ScalarType.Int64, []), boolean, vector],
                    [new(identity, [1]), new(add, [2, 2])], [3, 4], budget);
                return new([vector], [new(ControlFlow.Repeat(repeat, 2, false), [0])], [1], budget);
            case OperationKind.Scan:
                var body = new TensorRegion([vector, vector], [new(add, [0, 1])], [2], budget);
                return new([vector, new(ScalarType.Float32, [2, side])],
                    [new(ControlFlow.Fold(body, 2, 0, false), [0, 1])], [2], budget);
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(OperationKind kind, int side, int seed)
    {
        var values = new float[side];
        var sequence = new float[2 * side];
        var result = new float[side];
        byte choose = (byte)(seed & 1);
        for (int i = 0; i < side; ++i)
        {
            float x = values[i] = ((seed + i) % 17 - 8) * .125f;
            sequence[i] = ((i + 1) % 5 - 2) * .25f;
            sequence[i + side] = ((i + 4) % 7 - 3) * .5f;
            result[i] = kind switch
            {
                OperationKind.If => choose == 0 ? x : -x,
                OperationKind.Loop => x * 4,
                OperationKind.Scan => x + sequence[i] + sequence[i + side],
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        }
        byte[][] data = kind switch
        {
            OperationKind.If => [[choose], Bytes(values)],
            OperationKind.Loop => [Bytes(values)],
            _ => [Bytes(values), Bytes(sequence)]
        };
        return (data, Bytes(result));

        static byte[] Bytes(float[] array) => MemoryMarshal.AsBytes(array.AsSpan()).ToArray();
    }
}
