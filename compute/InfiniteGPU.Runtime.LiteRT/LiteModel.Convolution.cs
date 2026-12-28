using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime.LiteRT;

internal static partial class LiteModel
{
    // Keep filters as graph inputs. No weight data may be observed while compiling a region.
    private static void WriteConvolution(LiteWriter writer, TensorRegion region, ReadOnlySpan<int> inputs,
        int output, Convolution window)
    {
        var image = region.Values[inputs[0]];
        var filter = region.Values[inputs[1]];
        var result = region.Values[output];
        if (window.Axes.Length is not (1 or 2) || image.Type != ScalarType.Float32 ||
            filter.Type != ScalarType.Float32 || result.Type != ScalarType.Float32 ||
            window.HasBias && region.Values[inputs[2]].Type != ScalarType.Float32)
            throw Unsupported(window);

        bool same = SamePadding(window, image, filter);
        int channels = checked((int)filter.Dimensions[0]);
        bool depthwise = window.Groups > 1 && window.Groups == image.Dimensions[1];
        // For regular and grouped Conv2D, allow for im2col on *all* input channels.
        // DEPTHWISE_CONV_2D uses one filter per output channel and no patch matrix.
        if (!depthwise)
        {
            long positions = result.Bytes / sizeof(float) / channels;
            long column = filter.Bytes / channels * window.Groups;
            if (column > MaxTensorBytes / positions) throw Unsupported(window);
            writer.Reserve(positions * column);
        }
        int source = AsImage(writer, image, inputs[0]);
        int weights = AsImage(writer, filter, inputs[1]);
        var destination = ImageShape(result);
        int nhwc = ToChannelsLast(writer, ImageShape(image), source);
        int kernel = ToChannelsLast(writer, ImageShape(filter), weights, depthwise);
        int computed = writer.Value(ChannelsLast(destination));
        int bias = window.HasBias ? inputs[2] : writer.ZeroBias(channels);
        var builtin = depthwise
            ? new LiteBuiltin(4, LiteOptions.DepthwiseConv2D, Version: window.Axes.Any(a => a.Dilation > 1) ? 2 : 1,
                Flag: same, Axis: checked((int)(channels / window.Groups)), Window: window)
            : new LiteBuiltin(3, LiteOptions.Conv2D, Flag: same, Window: window);
        writer.Operator(builtin, [nhwc, kernel, bias], computed, null);
        FromChannelsLast(writer, result, computed, output);
    }

    private static bool SamePadding(Convolution window, TensorSpec image, TensorSpec filter)
    {
        bool valid = window.Padding is PaddingMode.Valid || window.Padding == PaddingMode.Explicit &&
            window.Axes.All(axis => axis.Before == 0 && axis.After == 0);
        for (int i = 0; i < window.Axes.Length; i++)
        {
            var axis = window.Axes[i];
            // Some kernels narrow these fields when preparing their native convolution parameters.
            if (axis.Stride > short.MaxValue || axis.Dilation > short.MaxValue) throw Unsupported(window);
            long input = image.Dimensions[i + 2];
            long effective = (filter.Dimensions[i + 2] - 1) * axis.Dilation + 1;
            if (effective + input > int.MaxValue) throw Unsupported(window);
            if (valid) continue;

            // TFLite places an odd padding element after the image. Accept explicit or lower
            // padding only when every axis is exactly equivalent, including stride rounding.
            long pad = Math.Max(0, (input - 1) / axis.Stride * axis.Stride + effective - input);
            if (pad / 2 > short.MaxValue ||
                window.Padding == PaddingMode.SameLower && (pad & 1) != 0 ||
                window.Padding == PaddingMode.Explicit && (axis.Before != pad / 2 || axis.After != pad - pad / 2))
                throw Unsupported(window);
        }
        return !valid;
    }
}
