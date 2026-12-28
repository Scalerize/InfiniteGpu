using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class CopyOutputOracle
{
    private static Case Image(LibrarySchema schema)
    {
        var pure = AtenOperations.FunctionalEquivalent(schema)!;
        var kind = AtenOperations.Kind(pure);
        switch (kind)
        {
            case OperationKind.DepthToSpace:
                return Reorder([1, 4, 1, 2], [1, 1, 2, 4], [1, 3, 2, 4, 5, 7, 6, 8], "upscale_factor");
            case OperationKind.SpaceToDepth:
                return Reorder([1, 1, 2, 4], [1, 4, 1, 2], [1, 3, 2, 4, 5, 7, 6, 8], "downscale_factor");
            case OperationKind.ChannelShuffle:
                return Reorder([1, 4, 1, 2], [1, 4, 1, 2], [1, 2, 5, 6, 3, 4, 7, 8], "groups");
            case OperationKind.AveragePool:
            case OperationKind.GlobalAveragePool:
            {
                bool global = kind == OperationKind.GlobalAveragePool;
                int rank = schema.Name[^2] - '0';
                int[] shape = [1, 2, 4, .. Enumerable.Repeat(1, rank - 1)];
                int[] output = [.. shape];
                output[2] = global ? 1 : 2;
                var previous = new FxAtenCall("narrow_copy", "", [0], new(new AtenInteger("dim", 2),
                    new AtenInteger("start", 0), new AtenInteger("length", output[2])));
                var args = new AtenArguments(new AtenIntegers(global ? "output_size" : "kernel_size",
                    [global ? 1 : 2, .. Enumerable.Repeat(1L, rank - 1)]));
                return Make(shape, [1, 2, 3, 4, 5, 6, 7, 8], previous, args, output,
                    global ? [2.5f, 6.5f] : [1.5f, 3.5f, 5.5f, 7.5f]);
            }
            case OperationKind.Resize:
            case OperationKind.Pad:
            {
                bool constant = schema.Name == "constant_pad_nd";
                int rank = constant || ResizeGradientOracle.Filtered(pure) ? 2 : schema.Name[^2] - '0';
                int[] shape = [1, 1, .. Enumerable.Repeat(1, rank - 1), 2];
                int[] output = [.. shape];
                output[^1] = 4;
                long[] pad = [1, 1, .. Enumerable.Repeat(0L, 2 * rank - 2)];
                var previous = new FxAtenCall("constant_pad_nd", "", [0], new(new AtenIntegers("pad", pad)));
                if (ResizeGradientOracle.Filtered(pure))
                {
                    var sample = ResizeGradientOracle.Cases(pure).First();
                    return Make(shape, [0, 1], previous, sample.Arguments, output, sample.Expected);
                }
                if (kind == OperationKind.Resize)
                {
                    var target = new AtenIntegers("output_size", Array.ConvertAll(output[2..], d => (long)d));
                    if (pure.Attributes.Any(a => a.Name == "align_corners"))
                    {
                        var corners = new AtenFlag("align_corners", false);
                        AtenArguments interpolation = pure.Overload == "vec"
                            ? new(target, corners, new AtenNone("scale_factors")) : new(target, corners);
                        return Make(shape, [3, 7], previous, interpolation, output, [3, 4, 6, 7]);
                    }
                    AtenArguments args = pure.Overload == "vec" ? new(target, new AtenNone("scale_factors")) : new(target);
                    return Make(shape, [3, 7], previous, args, output, [3, 3, 7, 7]);
                }
                bool reflection = schema.Name.StartsWith("reflection", StringComparison.Ordinal);
                var padding = new AtenIntegers(constant ? "pad" : "padding", pad);
                AtenArguments arguments = constant ? new(padding, new AtenInteger("value", -2)) : new(padding);
                return Make(shape, [3, 7], previous, arguments, output,
                    constant ? [-2, 3, 7, -2] : reflection ? [7, 3, 7, 3] : [3, 3, 7, 7]);
            }
            default:
                throw new InvalidDataException("A private image output has no independent sample.");
        }

        Case Reorder(int[] shape, int[] output, float[] result, string argument) =>
            Make(shape, [1, 2, 3, 4, 5, 6, 7, 8],
                new("view_copy", "", [0], new(new AtenIntegers("size", Array.ConvertAll(output, d => (long)d)))),
                new(new AtenInteger(argument, 2)), output, result);

        Case Make(int[] shape, float[] data, FxAtenCall previous, AtenArguments args, int[] output, float[] expected) =>
            new([Float(shape, data)], previous,
                new(schema.Name, schema.Overload, [0, 1], args), Float(output, expected));
    }
}
