using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class SizedImageOracle
{
    internal const int Calls = 24;
    internal static bool Matches(LibrarySchema schema) =>
        schema.Name is "__interpolate" or "__upsample" or "__upsample_bilinear" or "__upsample_nearest";

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "explicit image sizes", Calls, Matches, Cases);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        bool list = schema.Overload.StartsWith("size_list", StringComparison.Ordinal);
        bool fixedBilinear = schema.Name == "__upsample_bilinear";
        yield return Example(fixedBilinear, fixedBilinear);
        if (schema.Name is "__upsample" or "__interpolate")
        {
            yield return Example(true, true);
            yield return Example(true, false);
        }

        TensorCase Example(bool linear, bool aligned)
        {
            float[] positions = !linear ? [0,0,1,1] : aligned ? [0,.5f,1] : [0,.25f,.75f,1];
            int height = positions.Length, width = list ? 2 : height;
            float[] signal = [-1,3,7,11];
            var expected = new float[height * width];
            for (int y = 0; y < height; ++y)
            for (int x = 0; x < width; ++x)
                expected[y * width + x] = -1 + 8 * positions[y] + 4 * (list ? x : positions[x]);
            AtenArgument size = list ? new AtenIntegers("size", [height, width]) : new AtenInteger("size", height);
            var arguments = linear && !fixedBilinear
                ? new AtenArguments(size, new AtenText("mode", "bilinear"), new AtenFlag("align_corners", aligned))
                : new AtenArguments(size);
            var input = new FxTensor(FxElementType.Float32, [1,1,2,2], MemoryMarshal.AsBytes(signal.AsSpan()).ToArray());
            return new([input], arguments, expected, [1,1,height,width]);
        }
    }
}
