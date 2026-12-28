using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class MatrixOracle
{
    private static Sample FourBitSample(bool pack)
    {
        const int rows = 3, width = 64, group = 32;
        int n = pack ? 16 : 32;
        var codes = new int[n * width];
        for (int j = 0; j < n; ++j)
            for (int k = 0; k < width; ++k)
                codes[j * width + k] = (3 * j + k * k + k / 3) & 15;
        if (pack)
        {
            var bytes = new byte[n * width / 2];
            for (int j = 0; j < n; ++j)
                for (int k = 0; k < width; ++k)
                    bytes[(k * n + j) / 2] += (byte)(codes[j * width + k] * (j % 2 == 0 ? 1 : 16));
            return new([I([n, width], codes)], new(new AtenInteger("innerKTiles", 2)),
                [new(FxElementType.UInt8, [n, width / 2], bytes)]);
        }

        var x = Enumerable.Range(0, rows * width).Select(i => (i % 9 - 4) * .5f).ToArray();
        var parameters = new float[width / group * n * 2];
        var output = new float[rows * n];
        for (int j = 0; j < n; ++j)
            for (int g = 0; g < width / group; ++g)
            {
                float scale = (1 + (g + j) % 4) * .125f, bias = ((g + j) % 3 - 1) * .25f;
                parameters[(g * n + j) * 2] = scale;
                parameters[(g * n + j) * 2 + 1] = bias;
                for (int k = g * group; k < (g + 1) * group; ++k)
                    for (int i = 0; i < rows; ++i)
                        output[i * n + j] += x[i * width + k] * ((codes[j * width + k] - 8) * scale + bias);
            }
        return new([F([rows, width], x), I([n, width], codes), F([width / group, n, 2], parameters)],
            new(new AtenInteger("qGroupSize", group)), [F([rows, n], output)]);
    }
}
