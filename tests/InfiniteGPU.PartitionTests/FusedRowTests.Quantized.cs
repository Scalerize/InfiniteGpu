using Onnx;

namespace InfiniteGPU.PartitionTests;

public sealed partial class FusedRowTests
{
    private static SharedInputFixture Packed(bool withBias)
    {
        var g = new Sample("packed");
        var names = new List<string>
        {
            g.Vectors("x", 3, 32),
            g.Feed("w", Enumerable.Range(0, 80).Select(i => (byte)(13 * i)).ToArray(), [5, 2, 8]),
            g.Feed("scales", Enumerable.Range(1, 10).Select(i => i / 256f).ToArray(), [10])
        };
        if (withBias)
        {
            names.Add(g.Feed("zeros", Enumerable.Repeat((byte)0x88, 5).ToArray(), [5, 1]));
            names.Add("");
            names.Add(g.Numbers("bias", [5]));
        }
        var result = g.Run("MatMulNBits", names.ToArray(), "z", true, Int("K", 32),
            Int("N", 5), Int("bits", 4), Int("block_size", 16), Int("accuracy_level", 1));
        return g.Finish(result, 3, 5);
    }

    private static SharedInputFixture Quantized(string name)
    {
        var g = new Sample(name);
        if (name == "PerChannel")
        {
            string scale = g.Feed("scale", new[] { .03f, .05f, .1f, .12f, .07f }, [5]);
            string zero = g.Feed("zero", new byte[] { 105, 110, 115, 120, 125 }, [5]);
            var quant = g.Run("QuantizeLinear", [g.Vectors("x", 3, 5), scale, zero], "qx", false, Int("axis", 2));
            return g.Finish(g.Run("DequantizeLinear", [quant, scale, zero], "z", false, Int("axis", -1)), 3, 5);
        }

        int[] scalar = name == "SingleScale" ? [1] : [];
        string factor = g.Feed("xscale", new[] { .0625f }, scalar);
        string center = g.Feed("xzero", new byte[] { 128 }, scalar);
        bool image = name is "QLinearConv" or "ConvChannels" or "QLinearAveragePool" or "QLinearGlobalAveragePool";
        bool binary = name is "QLinearAdd" or "QLinearMul" or "PairedMul";
        int[] features = image ? [4, 5, 5] : [3, binary ? 5 : 16];
        string Quantize(string id) =>
            g.Run("QuantizeLinear", [g.Vectors(id, features), factor, center], "q" + id);
        var x = Quantize("x");
        if (name == "MatMulIntegerToFloat")
            return g.Finish(g.Run(name, [x, g.Bytes("w", [16, 5]), factor, factor, center, center,
                g.Numbers("b", [5])], "z", true), 3, 5);
        bool softmax = name == "QLinearSoftmax";
        string scaleY = g.Feed("yscale", new[] { softmax ? 1f / 256 : .03125f }, []);
        string zeroY = g.Feed("yzero", new[] { (byte)(softmax ? 0 : 128) }, []);
        string[] Pair(string right) => [x, factor, center, right, factor, center, scaleY, zeroY];
        string[] Single() => [x, factor, center, scaleY, zeroY];
        SharedInputFixture Done(string output, params int[] shape) =>
            g.Finish(g.Run("DequantizeLinear", [output, scaleY, zeroY], "z"), shape);

        return name switch
        {
            "QLinearMatMul" or "SingleScale" =>
                Done(g.Run("QLinearMatMul", Pair(g.Bytes("w", [16, 5])), "q"), 3, 5),
            "ConvChannels" => Done(g.Run("QLinearConv", [x, factor, center, g.Bytes("w", [5, 4, 3, 3]),
                g.Feed("channels", new[] { .02f, .04f, .06f, .08f, .1f }, [5]),
                g.Feed("centers", Enumerable.Repeat((byte)128, 5).ToArray(), [5]),
                scaleY, zeroY, g.Feed("bias", new[] { -2, -1, 0, 1, 2 }, [5])], "q"), 5, 3, 3),
            "QLinearConv" => Done(g.Run(name, Pair(g.Bytes("w", [5, 4, 3, 3])), "q"), 5, 3, 3),
            "QLinearAveragePool" => Done(g.Run(name, Single(), "q", true, new AttributeProto
                { Name = "kernel_shape", Type = AttributeProto.Types.AttributeType.Ints, Ints = { 3, 3 } }), 4, 3, 3),
            "QLinearGlobalAveragePool" => Done(g.Run(name, Single(), "q", true), 4, 1, 1),
            "QLinearSoftmax" => Done(g.Run(name, Single(), "q", true, Int("axis", -1), Int("opset", 13)), 3, 16),
            "QLinearAdd" or "QLinearMul" => Done(g.Run(name, Pair(g.Bytes("offset", [5])), "q", true), 3, 5),
            "PairedMul" => Done(g.Run("QLinearMul", Pair(Quantize("rhs")), "q", true), 3, 5),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
    }
}
