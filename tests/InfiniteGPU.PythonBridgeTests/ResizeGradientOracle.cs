using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ResizeGradientOracle
{
    internal const int FilterCount = 7;
    internal const int FilterGradientCalls = 34;
    internal const int Count = 21 + FilterCount;
    internal const int GradientCalls = 102 + FilterGradientCalls;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model, bool filters = false) =>
        TensorOracle.Run(runtime, model, "resize backward", filters ? FilterCount : Count,
            schema => !schema.WritesState && AtenOperations.Kind(schema) == OperationKind.ResizeGradient &&
                (!filters || Filtered(schema)), Cases);

    internal static void Gradients(string runtime, string model, bool filters = false) =>
        TensorOracle.Run(runtime, model, "resize derivatives", filters ? FilterGradientCalls : GradientCalls,
            schema => !schema.WritesState && AtenOperations.Kind(schema) == OperationKind.Resize &&
                !SizedImageOracle.Matches(schema) && (!filters || Filtered(schema)),
            Cases, gradients: true, varySeed: true);

    internal static bool Filtered(LibrarySchema schema) =>
        schema.Name.StartsWith("upsample_bicubic2d", StringComparison.Ordinal) ||
        schema.Name.StartsWith("_upsample_bicubic2d_aa", StringComparison.Ordinal) ||
        schema.Name.StartsWith("_upsample_bilinear2d_aa", StringComparison.Ordinal);

    private static IEnumerable<TensorCase> FilterCases(LibrarySchema schema, bool reverse)
    {
        bool aa = schema.Name.EndsWith("_aa", StringComparison.Ordinal) ||
            schema.Name.EndsWith("_aa_backward", StringComparison.Ordinal);
        bool linear = schema.Name.Contains("bilinear", StringComparison.Ordinal);
        float[] up = linear ? [0, .25f, .75f, 1] :
            aa ? [-3f/34, 29f/140, 111f/140, 37f/34] : [-27f/256, 29f/128, 99f/128, 283f/256];
        float[] down = linear ? [3f/7, 3f/7, 1f/7, 0] :
            aa ? [111f/242, 111f/242, 29f/242, -9f/242] : [.5f, 19f/32, -3f/32, 0];
        yield return Make([0, 1], up, [0, 1, 0, 0], [up[2], up[1]]);
        yield return Make([0, 1, 0, 0], [down[1], down[2]], [1, 0], down);
        if (schema.Overload == "vec")
            yield return Make([0, 1, 0, 0], [down[1], down[2]], [1, 0], down) with { Functional = true };
        if (!aa) yield return Make([0, 1], [0, .5f, 1], [0, 1, 0], [.5f, .5f], aligned: true);

        TensorCase Make(float[] image, float[] resized, float[] seed, float[] adjoint, bool aligned = false)
        {
            int[] small = [1, 1, 1, image.Length], large = [1, 1, 1, resized.Length];
            var args = new List<AtenArgument> { new AtenIntegers("output_size", [1, resized.Length]),
                new AtenFlag("align_corners", aligned) };
            if (reverse) args.Add(new AtenIntegers("input_size", [1, 1, 1, image.Length]));
            if (schema.Overload == "vec") args.Add(new AtenNone("scale_factors"));
            var input = new FxTensor(FxElementType.Float32, reverse ? large : small,
                MemoryMarshal.AsBytes((reverse ? seed : image).AsSpan()).ToArray());
            return new([input], new([.. args]), reverse ? adjoint : resized, reverse ? small : large)
                { NormalizedFilter = aa };
        }
    }

    internal static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        bool reverse = schema.Name.EndsWith("_backward", StringComparison.Ordinal);
        if (Filtered(schema))
        {
            foreach (var sample in FilterCases(schema, reverse)) yield return sample;
            yield break;
        }
        string name = reverse ? schema.Name[..^"_backward".Length] : schema.Name;
        int rank = name[^2] - '0';
        bool linear = name.Contains("linear", StringComparison.Ordinal);
        yield return Create(false, false);
        yield return Create(true, false);
        if (linear) yield return Create(true, true);
        if (schema.Overload == "vec") yield return Create(true, false) with { Functional = true };

        TensorCase Create(bool allAxes, bool aligned)
        {
            int[] small = [1, 1, .. Enumerable.Repeat(allAxes ? 2 : 1, rank - 1), 2];
            int[] large = Array.ConvertAll(small, n => n == 1 ? 1 : aligned ? 3 : 4);
            var attributes = new List<AtenArgument> { new AtenIntegers("output_size",
                Array.ConvertAll(large[2..], n => (long)n)) };
            if (linear) attributes.Add(new AtenFlag("align_corners", aligned));
            if (reverse) attributes.Add(new AtenIntegers("input_size", Array.ConvertAll(small, n => (long)n)));
            if (schema.Overload == "vec") attributes.Add(new AtenNone("scale_factors"));
            else if (allAxes && !aligned)
            {
                string[] scales = rank == 1 ? ["scales"] : rank == 2 ? ["scales_h", "scales_w"]
                    : ["scales_d", "scales_h", "scales_w"];
                foreach (string scale in scales) attributes.Add(new AtenNumber(scale, 2));
            }
            int left = small.Aggregate(1, (a, b) => a * b), right = large.Aggregate(1, (a, b) => a * b);
            float[] x = [.. Enumerable.Range(1, reverse ? right : left)
                .Select(i => allAxes && rank == 1 ? i * (i % 2 == 0 ? -.5f : .75f) : (float)i)];
            float[] y = new float[reverse ? left : right];
            // Explicit weights for 2->4 half-pixel or 2->3 aligned samples,
            // contracted across every active spatial dimension.
            float[] basis = !linear ? [0, 0, 1, 1] : aligned ? [0, .5f, 1] : [0, .25f, .75f, 1];
            for (int i = 0; i < left; ++i)
            for (int j = 0; j < right; ++j)
            {
                float mass = 1;
                int position = j;
                for (int axis = 0; axis < (allAxes ? rank : 1); ++axis)
                {
                    float fraction = basis[position % basis.Length];
                    mass *= ((i >> axis) & 1) == 1 ? fraction : 1f - fraction;
                    position /= basis.Length;
                }
                if (reverse) y[i] += x[j] * mass;
                else y[j] += x[i] * mass;
            }
            var input = new FxTensor(FxElementType.Float32, reverse ? large : small,
                MemoryMarshal.AsBytes(x.AsSpan()).ToArray());
            return new([input], new([.. attributes]), y, reverse ? small : large);
        }
    }
}
