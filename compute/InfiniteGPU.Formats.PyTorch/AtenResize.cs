using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static ResizeAdjoint ResizeGradientCall(LibrarySchema schema, AtenArguments args)
    {
        var source = new TensorSpec(ScalarType.Float32, args.Axes("input_size"));
        var forward = ResizeCall(schema, source, args);
        return new(forward, source.Dimensions.AsSpan());
    }

    private static ResizeOperation ResizeCall(LibrarySchema schema, TensorSpec input, AtenArguments args)
    {
        if (schema.Name is "__interpolate" or "__upsample" or "__upsample_bilinear" or "__upsample_nearest")
            return SizedImage(schema, input, args);
        int suffix = schema.Name.EndsWith("_backward", StringComparison.Ordinal) ? "_backward".Length : 0;
        string source = suffix == 0 ? schema.Name : schema.Name[..^suffix];
        bool filtered = source is "upsample_bicubic2d" or "_upsample_bicubic2d_aa" or "_upsample_bilinear2d_aa";
        int spatial = filtered ? 2 : source[^2] - '0';
        int rank = input.Dimensions.Length;
        if (rank != spatial + 2 || args.Get("output_size") is not AtenIntegers lengths ||
            lengths.Values.Length != spatial || args.Get("scale_factors") is not (null or AtenNone))
            throw Unsupported();
        string[] keys = spatial switch
        {
            1 => ["scales"],
            2 => ["scales_h", "scales_w"],
            3 => ["scales_d", "scales_h", "scales_w"],
            _ => throw Invalid()
        };
        for (int i = 0; i < spatial; i++)
        {
            string key = keys[i];
            if (args.Get(key) is null or AtenNone) continue;
            double scale = args.Number(key, 0);
            if (scale is not (1 or 2 or 4 or 8 or 16) && !(filtered && scale is .5 or .25 or .125 or .0625) ||
                scale * input.Dimensions[i + 2] != lengths.Values[i])
                throw Unsupported();
        }
        if (filtered)
        {
            bool aligned = args.Flag("align_corners");
            ResizeSampling sampling = source switch
            {
                "upsample_bicubic2d" => aligned ? ResizeSampling.BicubicAligned : ResizeSampling.BicubicHalfPixel,
                "_upsample_bicubic2d_aa" when !aligned => ResizeSampling.AntialiasBicubic,
                "_upsample_bilinear2d_aa" when !aligned => ResizeSampling.AntialiasBilinear,
                _ => throw Unsupported()
            };
            return new FilteredResize(sampling, input.Dimensions.AsSpan(), lengths.Values);
        }
        long[] axes = [.. Enumerable.Range(2, spatial).Select(i => (long)i)];
        return args.Get("align_corners") is AtenFlag flag
            ? new LinearResize(rank, lengths.Values, true, flag.Value, axes)
            : new NearestResize(rank, lengths.Values, true, axes);
    }

    // The JIT schemas encode both dimensions in a single integer or an exact
    // list. Retain the schema explicitly but share the existing Resize family.
    private static ResizeOperation SizedImage(LibrarySchema schema, TensorSpec input, AtenArguments args)
    {
        if (input.Type != ScalarType.Float32 || input.Dimensions.Length != 4 ||
            args.Get("scale_factor") is not (null or AtenNone) ||
            args.Get("recompute_scale_factor") is not (null or AtenNone) || args.Flag("antialias"))
            throw Unsupported();
        long[] shape = args.Get("size") switch
        {
            AtenInteger side => [side.Value, side.Value],
            AtenIntegers { Values.Length: 2 } sizes => sizes.Values,
            _ => throw Unsupported()
        };
        const int rank = 4;
        if (schema.Name == "__upsample_bilinear")
            return new LinearResize(rank, shape, true, true, [2,3]);
        var align = args.Get("align_corners");
        string mode = (args.Get("mode") as AtenText)?.Value ?? "nearest";
        return mode switch
        {
            "nearest" when align is null or AtenNone => new NearestResize(rank, shape, true, [2,3]),
            "bilinear" when align is AtenFlag flag => new LinearResize(rank, shape, true, flag.Value, [2,3]),
            _ => throw Unsupported()
        };
    }
}
