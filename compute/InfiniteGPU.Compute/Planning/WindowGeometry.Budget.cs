using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record WindowGeometry
{
    public long[] ImageWorkspace(long binaryBytes, int imagePixels, int tile, bool features)
    {
        if (Image is not { } image || binaryBytes < 0 || imagePixels < 0 || tile < 1) throw new ArgumentOutOfRangeException();
        checked
        {
            var bytes = new long[ImageBlocks];
            long input = (long)Resolution * image.Width;
            var state = After(0);
            long retained = 0;
            var outputs = image.Outputs ?? [];
            int next = 0;
            bytes[0] = binaryBytes + 8L * Math.Max(input, imagePixels) +
                (9L * input + 4L * state.Elements) * sizeof(float);
            if (outputs is [{ Block: 0 }, ..])
            {
                retained += state.Elements;
                next++;
            }
            for (int group = 0; group < Depths.Length && Index(group) <= Depth; ++group)
            {
                long side = Side(state.Height, state.Width);
                long area = side * side;
                long windows = ((state.Height + side - 1) / side) * ((state.Width + side - 1) / side);
                long rows = Math.Min(windows, Math.Max(1L, tile / area)) * area;
                long queryRows = Math.Min(rows, tile);
                long biasRows = Math.Min(area, tile);
                long width = Channels[group];
                long offsets = (2 * side - 1) * (2 * side - 1);
                long bias = offsets * (2L * (image.BiasChannels?[group] ?? 0) + Heads[group] + 8L);
                long attention = windows * area * (6 * width + 4) + rows * width * 12 +
                    (4L * queryRows + 4 * biasRows) * area * Heads[group] + bias;
                long mlp = state.Elements * 6 + Math.Min(tile, state.Rows) * (3L * Expansions[group] + 4 * width);
                long work = retained + Math.Max(mlp, attention);
                Array.Fill(bytes, work * sizeof(float), Index(group), Depths[group]);
                if (next < outputs.Length && outputs[next].Block == EndOf(group))
                {
                    retained += state.Elements;
                    next++;
                }
                state = After(EndOf(group));
            }
            long final = Pyramid ? retained * 64L : features || image.Classes == 0
                ? FeatureMatrixFile.Workspace(state.Elements, state.Channels, 3) :
                (4L * state.Elements + 4L * image.Classes) * sizeof(float);
            bytes[^1] = Math.Max(bytes[^1], final);
            return bytes;
        }
    }
}
