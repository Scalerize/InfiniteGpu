using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal readonly record struct QuantizedCase(bool LeftZero, bool RightZero, bool Bias)
{
    internal static bool Supports(OperationKind kind) => kind is OperationKind.MatMulInteger or
        OperationKind.ConvInteger or OperationKind.QLinearMatMul or OperationKind.QLinearConv;

    internal static IEnumerable<QuantizedCase> Cases(OperationKind kind)
    {
        yield return new(true, true, false);
        if (kind == OperationKind.QLinearConv) yield return new(true, true, true);
        if (kind is OperationKind.MatMulInteger or OperationKind.ConvInteger)
        {
            yield return new(false, false, false);
            yield return new(true, false, false);
            yield return new(false, true, false);
        }
    }

    internal TensorRegion Build(OperationKind kind, int side)
    {
        bool convolution = kind is OperationKind.ConvInteger or OperationKind.QLinearConv;
        var product = new QuantizedProduct(kind, convolution ? new Convolution(2, 1, Bias, [], [], []) : null,
            LeftZero, RightZero);
        TensorSpec data = new(ScalarType.UInt8, convolution ? [1, 1, side + 1, side + 1] : [side, 4]);
        TensorSpec weight = new(ScalarType.UInt8, convolution ? [1, 1, 2, 2] : [4, side]);
        TensorSpec zero = new(ScalarType.UInt8, []);
        TensorSpec scale = new(ScalarType.Float32, []);
        List<TensorSpec> inputs = [data];
        if (product.Rescale)
        {
            inputs.AddRange([scale, zero, weight, scale, zero, scale, zero]);
            if (Bias) inputs.Add(new(ScalarType.Int32, [1]));
        }
        else
        {
            inputs.Add(weight);
            if (LeftZero) inputs.Add(zero);
            if (RightZero) inputs.Add(zero);
        }
        return new(inputs, [new(product, [.. Enumerable.Range(0, inputs.Count)])], [inputs.Count], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed, int side)
    {
        var op = (QuantizedProduct)program.Steps[0].Operation;
        var inputs = program.Values.Take(program.InputCount).Select(s => new byte[s.Bytes]).ToArray();
        var expected = new byte[program.Values[^1].Bytes];
        int left = op.LeftZero ? 137 : 0;
        int right = op.RightZero ? 93 : 0;
        int bias = op.Window?.HasBias == true ? -17 : 0;
        if (op.LeftZero) inputs[op.LeftOffset][0] = (byte)left;
        if (op.RightZero) inputs[op.RightOffset][0] = (byte)right;
        if (op.Rescale)
        {
            inputs[1] = BitConverter.GetBytes(.25f);
            inputs[4] = BitConverter.GetBytes(.125f);
            inputs[6] = BitConverter.GetBytes(.5f);
            inputs[7][0] = 127;
            if (bias != 0) inputs[8] = BitConverter.GetBytes(bias);
        }
        byte[] data = inputs[0], weight = inputs[op.Right];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)((i * 13 + seed) % 35 + (op.LeftZero ? 120 : 0));
        for (int i = 0; i < weight.Length; i++) weight[i] = (byte)((i * 19 + seed) % 23 + (op.RightZero ? 82 : 0));
        for (int row = 0; row < side; row++)
        for (int col = 0; col < side; col++)
        {
            int value = bias;
            for (int k = 0; k < 4; k++)
            {
                int a = op.Window == null ? row * 4 + k : (row + k / 2) * (side + 1) + col + k % 2;
                int b = op.Window == null ? k * side + col : k;
                value += (data[a] - left) * (weight[b] - right);
            }
            int output = row * side + col;
            if (op.Rescale) expected[output] = (byte)Math.Clamp(Math.Round(value / 16d) + 127, 0, 255);
            else MemoryMarshal.Cast<byte, int>(expected)[output] = value;
        }
        return (inputs, expected);
    }
}
