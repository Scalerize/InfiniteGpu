using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class MatrixOracle
{
    private static Sample Encoded(LibrarySchema schema)
    {
        static FxTensor Encode(int[] shape, bool signed, double scale, int zero, params byte[] data)
        {
            var bytes = new byte[AffineParameters.PrefixBytes + data.Length];
            BitConverter.GetBytes(scale).CopyTo(bytes, 0);
            BitConverter.GetBytes((long)zero).CopyTo(bytes, sizeof(double));
            data.CopyTo(bytes, AffineParameters.PrefixBytes);
            return new(signed ? FxElementType.QInt8 : FxElementType.QUInt8, shape, bytes);
        }

        var raw = new FxTensor(FxElementType.Int8, [2, 3], [1, 252, 8, 254, 5, 0]);
        var encoded = Encode([2, 3], true, .5, -2, raw.Data);
        var real = F([2, 3], 1.5f, -1, 5, 0, 3.5f, 1);
        var scale = new AtenNumber("scale", .5);
        var zero = new AtenInteger("zero_point", -2);
        var signed = new AtenType("dtype", ScalarType.Int8);
        var unsigned = new AtenType("dtype", ScalarType.UInt8);
        if (AtenOperations.IsAffineList(schema))
        {
            FxTensor[] pieces = [F([2], 1, -1), F([1, 3], 0, 1, -.5f)];
            FxTensor[] codes = [Encode([2], true, .5, 2, 4, 0), Encode([1, 3], true, .25, -3, 253, 1, 251)];
            return schema.Name == "dequantize" ? new(codes, new(), pieces) :
                new([.. pieces, F([2], .5f, .25f),
                    new(FxElementType.Int64, [2], [.. BitConverter.GetBytes(2L), .. BitConverter.GetBytes(-3L)])],
                    new(signed), codes);
        }
        switch (schema.Name)
        {
            case "_make_per_channel_quantized_tensor":
            case "quantize_per_channel":
            case "q_per_channel_scales":
            case "q_per_channel_zero_points":
            {
                var axis = new AtenInteger("axis", 1);
                var scales = new FxTensor(FxElementType.Float64, [2], [.. BitConverter.GetBytes(.5), .. BitConverter.GetBytes(.25)]);
                var zeros = new FxTensor(FxElementType.Int64, [2], [.. BitConverter.GetBytes(2L), .. BitConverter.GetBytes(3L)]);
                var storage = new FxTensor(FxElementType.UInt8, [2, 2], [4, 5, 0, 7]);
                var channels = new FxTensor(FxElementType.QUInt8, [2, 2],
                    [.. BitConverter.GetBytes(.5), .. BitConverter.GetBytes(2L), .. BitConverter.GetBytes(.25),
                        .. BitConverter.GetBytes(3L), .. storage.Data]) { ChannelAxis = 1 };
                return schema.Name switch
                {
                    "_make_per_channel_quantized_tensor" => new([storage, scales, zeros], new(axis), [channels]),
                    "quantize_per_channel" => new([F([2, 2], 1, .5f, -1, 1), scales, zeros], new(axis, unsigned), [channels]),
                    "q_per_channel_scales" => new([channels], new(), [scales]),
                    _ => new([channels], new(), [zeros])
                };
            }
            case "_make_per_tensor_quantized_tensor": return new([raw], new(scale, zero), [encoded]);
            case "dequantize": return new([encoded], new(), [real]);
            case "int_repr": return new([encoded], new(), [raw]);
            case "quantize_per_tensor" when schema.Overload == "tensor_qparams":
                return new([real, F([], .5f), I([], -2)], new(signed), [encoded]);
            case "quantize_per_tensor":
                return new([F([5], -10, 0, .25f, .75f, 257)], new(scale, new AtenInteger("zero_point", 2), unsigned),
                    [Encode([5], false, .5, 2, 0, 2, 2, 4, 255)]);
            case "quantize_per_tensor_dynamic":
                return new([F([5], -128, -1, 0, 1, 127)], new(signed, new AtenFlag("reduce_range", false)),
                    [Encode([5], true, 1, 0, 128, 255, 0, 1, 127)]);
            case "quantized_batch_norm":
                return new([Encode([1, 2, 1, 3], false, .5, 4, 4, 6, 8, 2, 4, 10),
                        F([2], 1, 2), F([2], 0, 1), F([2], 1, -1), F([2], 1, 4)],
                    new(new AtenNumber("eps", 0), new AtenNumber("output_scale", .25),
                        new AtenInteger("output_zero_point", 8)),
                    [Encode([1, 2, 1, 3], false, .25, 8, 4, 8, 12, 12, 16, 28)]);
            case "quantized_max_pool1d":
            case "quantized_max_pool2d":
            case "quantized_max_pool3d":
                int rank = schema.Name[^2] - '0';
                int length = 2 << rank;
                int[] shape = [1, 1, .. Enumerable.Repeat(2, rank - 1), 4];
                int[] result = [.. Enumerable.Repeat(1, rank + 1), 2];
                long[] kernel = [.. Enumerable.Repeat(2L, rank)];
                return new([Encode(shape, false, .25, 2, [.. Enumerable.Range(1, length).Select(i => (byte)i)])],
                    new(new AtenIntegers("kernel_size", kernel), new AtenIntegers("stride", kernel),
                        new AtenIntegers("padding", new long[rank]), new AtenIntegers("dilation", [.. Enumerable.Repeat(1L, rank)])),
                    [Encode(result, false, .25, 2, (byte)(length - 2), (byte)length)]);
            default: throw new InvalidDataException("Unknown quantized tensor fixture.");
        }
    }
}
