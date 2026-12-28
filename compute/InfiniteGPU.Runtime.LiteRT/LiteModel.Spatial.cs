using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Runtime.LiteRT;

internal static partial class LiteModel
{
    // NCW is treated as NCHW with a unit height. No filter or input bytes are read here.
    private static TensorSpec ImageShape(TensorSpec spec)
    {
        var d = spec.Dimensions;
        return d.Length == 3 ? new(spec.Type, [d[0], d[1], 1, d[2]]) : spec;
    }

    private static TensorSpec ChannelsLast(TensorSpec spec)
    {
        var d = spec.Dimensions;
        return new(spec.Type, [d[0], d[2], d[3], d[1]]);
    }

    private static int AsImage(LiteWriter writer, TensorSpec spec, int input) =>
        spec.Dimensions.Length == 3 ? Reshape(writer, input, ImageShape(spec)) : input;

    private static int ToChannelsLast(LiteWriter writer, TensorSpec image, int source, bool depthwise = false)
    {
        var d = image.Dimensions;
        // TFL3 depthwise filters are [1,H,W,channels*multiplier] rather than OHWI.
        int result = writer.Value(depthwise ? new(image.Type, [1, d[2], d[3], d[0]]) : ChannelsLast(image));
        writer.Operator(new(39, LiteOptions.Transpose), [source], result, depthwise ? [1, 2, 3, 0] : [0, 2, 3, 1]);
        return result;
    }

    private static void FromChannelsLast(LiteWriter writer, TensorSpec spec, int source, int output)
    {
        int image = spec.Dimensions.Length == 3 ? writer.Value(ImageShape(spec)) : output;
        writer.Operator(new(39, LiteOptions.Transpose), [source], image, [0, 3, 1, 2]);
        if (image != output) Reshape(writer, image, spec, output);
    }

    private static void WriteSpatial(LiteWriter writer, TensorRegion region, RegionStep step, int output)
    {
        int source = step.Inputs[0];
        var input = region.Values[source];
        var result = region.Values[output];
        int rank = input.Dimensions.Length;
        if (input.Type != ScalarType.Float32 || rank is not (3 or 4)) throw Unsupported(step.Operation);
        var destination = ImageShape(result);
        int[]? parameters = null;
        LiteBuiltin builtin;
        switch (step.Operation)
        {
            case Pooling pool:
                bool same = PoolPadding(pool, input);
                builtin = new(pool.Kind == AveragePool ? 1 : 17, LiteOptions.Pool2D, Flag: same, Pool: pool);
                break;
            case ResizeOperation resize when result.Dimensions[0] == input.Dimensions[0] &&
                                             result.Dimensions[1] == input.Dimensions[1]:
                builtin = resize.Sampling switch
                {
                    ResizeSampling.Nearest => new(97, LiteOptions.ResizeNearestNeighbor),
                    ResizeSampling.LinearAligned => new(23, LiteOptions.ResizeBilinear, Flag: true),
                    ResizeSampling.LinearHalfPixel => new(23, LiteOptions.ResizeBilinear, Version: 3, Right: true),
                    _ => throw Unsupported(resize)
                };
                parameters = [checked((int)destination.Dimensions[2]), checked((int)destination.Dimensions[3])];
                break;
            case ChannelRearrangement block when rank == 4 && block.Kind is DepthToSpace or SpaceToDepth:
                builtin = block.Kind == DepthToSpace
                    ? new(5, LiteOptions.DepthToSpace, Axis: (int)block.Factor)
                    : new(26, LiteOptions.SpaceToDepth, Axis: (int)block.Factor);
                if (block is { Order: BlockOrder.Crd, Kind: DepthToSpace })
                    source = SwapChannelGroups(writer, input, source, result.Dimensions[1]);
                break;
            default:
                throw Unsupported(step.Operation);
        }
        int nhwc = ToChannelsLast(writer, ImageShape(input), AsImage(writer, input, source));
        int spatial = writer.Value(ChannelsLast(destination));
        writer.Operator(builtin, [nhwc], spatial, parameters);
        if (step.Operation is ChannelRearrangement { Order: BlockOrder.Crd, Kind: SpaceToDepth } order)
        {
            int dcr = writer.Value(result);
            FromChannelsLast(writer, result, spatial, dcr);
            SwapChannelGroups(writer, result, dcr, order.Factor * order.Factor, output);
        }
        else FromChannelsLast(writer, result, spatial, output);
    }

    private static bool PoolPadding(Pooling pool, TensorSpec input)
    {
        bool valid = pool.Axes.All(axis => axis.Before == 0 && axis.After == 0);
        if (!valid && pool.IncludePad) throw Unsupported(pool);
        for (int i = 0; i < pool.Axes.Length; ++i)
        {
            var axis = pool.Axes[i];
            if (axis.Dilation != 1 || axis.Stride > short.MaxValue || axis.Kernel > short.MaxValue)
                throw Unsupported(pool);
            if (valid) continue;
            // SAME places the odd padding element after the last sample. Average pooling
            // divides by the number of real samples, even at the boundary.
            long n = input.Dimensions[i + 2];
            long pad = Math.Max(0, (n - 1) / axis.Stride * axis.Stride + axis.Kernel - n);
            if (axis.Before != pad / 2 || axis.After != pad - pad / 2) throw Unsupported(pool);
        }
        return !valid;
    }

    private static int SwapChannelGroups(LiteWriter writer, TensorSpec spec, int input, long groups, int? output = null)
    {
        var d = spec.Dimensions;
        long inner = d[1] / groups;
        long spatial = spec.Bytes / sizeof(float) / d[0] / d[1];
        int grouped = Reshape(writer, input, new(spec.Type, [d[0], groups, inner, spatial]));
        int swapped = writer.Value(new(spec.Type, [d[0], inner, groups, spatial]));
        writer.Operator(new(39, LiteOptions.Transpose), [grouped], swapped, [0, 2, 1, 3]);
        return Reshape(writer, swapped, spec, output);
    }
}
