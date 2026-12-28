using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ColumnOracle
{
    internal const int Count = 12;
    internal const int GradientCalls = 12;

    internal static bool Includes(LibrarySchema schema) => !schema.WritesState &&
        AtenOperations.Kind(schema) is OperationKind.Im2Col or OperationKind.Col2Im;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "image patches and reconstruction", Count, Includes, Cases);

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "image patches and derivatives", GradientCalls,
            Includes, schema => Cases(schema).Where(example => example.Functional), gradients: true);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        bool fold = schema.Name == "col2im";
        foreach (var sample in new[]
        {
            Example(0, 2, 4, 4, 2, 2, 2, 2, 1, 1, 0, 0),
            Example(2, 2, 3, 4, 2, 2, 1, 1, 1, 1, 0, 0),
            Example(1, 1, 5, 6, 3, 2, 2, 1, 2, 1, 1, 1)
        })
        {
            yield return sample;
            yield return sample with { Functional = true };
        }

        TensorCase Example(int n, int c, int h, int w, int kh, int kw, int sh, int sw,
            int dh, int dw, int ph, int pw)
        {
            int oh = (h + 2 * ph - dh * (kh - 1) - 1) / sh + 1;
            int ow = (w + 2 * pw - dw * (kw - 1) - 1) / sw + 1;
            int[] shape = n == 0 ? [c, h, w] : [n, c, h, w];
            int[] patches = n == 0 ? [c * kh * kw, oh * ow] : [n, c * kh * kw, oh * ow];
            float[] image = new float[Math.Max(1, n) * c * h * w];
            float[] columns = new float[Math.Max(1, n) * c * kh * kw * oh * ow];
            float[] source = fold ? columns : image;
            for (int i = 0; i < source.Length; i++) source[i] = (i % 31 - 13) * .125f;
            for (int sample = 0; sample < Math.Max(1, n) * c; sample++)
            for (int i = 0; i < oh; i++)
            for (int j = 0; j < ow; j++)
            for (int y = 0; y < kh; y++)
            for (int x = 0; x < kw; x++)
            {
                int row = i * sh + y * dh - ph;
                int col = j * sw + x * dw - pw;
                if ((uint)row >= h || (uint)col >= w) continue;
                int pixel = (sample * h + row) * w + col;
                int cell = (((sample * kh + y) * kw + x) * oh + i) * ow + j;
                if (fold) image[pixel] += columns[cell];
                else columns[cell] = image[pixel];
            }
            var args = new List<AtenArgument>
            {
                new AtenIntegers("kernel_size", [kh, kw]), new AtenIntegers("stride", [sh, sw]),
                new AtenIntegers("dilation", [dh, dw]), new AtenIntegers("padding", [ph, pw])
            };
            if (fold) args.Add(new AtenIntegers("output_size", [h, w]));
            FxTensor tensor = new(FxElementType.Float32, fold ? patches : shape, MemoryMarshal.AsBytes(source.AsSpan()).ToArray());
            return new([tensor], new([.. args]), fold ? image : columns, fold ? shape : patches);
        }
    }
}
