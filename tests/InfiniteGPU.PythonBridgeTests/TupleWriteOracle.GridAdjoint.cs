using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal const int GridAdjointCalls = 6 * 8 + 4;
    internal const int GridAdjointWrites = 2;
    internal static bool IsGridAdjoint(LibrarySchema schema) => schema is { Name: "_grid_sampler_2d_cpu_fallback", Overload: "" } ||
        !AtenOperations.IsSpatialKernel(schema) &&
        AtenOperations.Kind(schema) is OperationKind.GridSampleGradient or OperationKind.AffineGridGradient;

    private static IEnumerable<Sample> GridAdjointSamples(LibrarySchema schema)
    {
        foreach (bool align in new[] { false, true })
        {
            var aligned = new AtenFlag("align_corners", align);
            if (schema.Name == "affine_grid_generator_backward")
            {
                foreach (int d in new[] { 2,3 })
                {
                    int[] shape = [1,.. Enumerable.Repeat(2,d),d];
                    float[] seed = new float[(1 << d) * d];
                    float[] expected = new float[d * (d+1)];
                    for (int i = 0; i < d; ++i)
                    {
                        seed[i] = i + 1;
                        for (int j = 0; j < d; ++j) expected[i*(d+1)+j] = seed[i] * (align ? -1 : -.5f);
                        expected[i*(d+1)+d] = seed[i];
                    }
                    var size = new AtenIntegers("size", [1,1,.. Enumerable.Repeat(2L,d)]);
                    yield return new([F(shape, seed)], new(size,aligned), [F([1,d,d+1],expected)]);
                }
                continue;
            }

            bool volume = schema.Name == "grid_sampler_3d_backward";
            bool direct = schema.Name == "_grid_sampler_2d_cpu_fallback";
            int axes = volume ? 3 : 2;
            int pixels = 1 << axes;
            var x = F([1,1,.. Enumerable.Repeat(2,axes)], [.. Enumerable.Range(1,pixels).Select(i => (float)i)]);
            var grid = F(volume ? [1,1,1,2,3] : [1,1,2,2], volume ? [0,0,0, 5,0,0] : [0,0, 5,0]);
            var dy = F(volume ? [1,1,1,1,2] : [1,1,1,2], 1,2);
            foreach (bool nearest in new[] { false,true })
            foreach (bool border in new[] { false,true })
            {
                var mode = new AtenInteger("interpolation_mode",nearest ? 1 : 0);
                var padding = new AtenInteger("padding_mode",border ? 1 : 0);
                if (direct)
                {
                    yield return new([x,grid], new(mode,padding,aligned),
                        [F([1,1,1,2], nearest ? 1 : 2.5f, !border ? 0 : nearest ? 2 : 3)]);
                    continue;
                }
                var dx = new float[pixels];
                var dg = new float[axes * 2];
                if (nearest)
                {
                    dx[0] = 1;
                    if (border) dx[1] = 2;
                }
                else
                {
                    for (int i = 0; i < pixels; ++i)
                        dx[i] = (border && i % 2 == 1 ? 5f : 1f) / pixels;
                    for (int i = 0; i < axes; ++i)
                    {
                        dg[i] = (1 << i) * (align ? .5f : 1f);
                        if (border && i != 0) dg[i + axes] = dg[i] * 2;
                    }
                }
                AtenArguments attributes = schema.Name == "_grid_sampler_2d_cpu_fallback_backward"
                    ? new(mode,padding,aligned)
                    : new(mode,padding,aligned,new AtenIntegers("output_mask", [1,1]));
                yield return new([dy,x,grid], attributes, [F(x.Shape,dx),F(grid.Shape,dg)]);
            }
        }
    }
}
