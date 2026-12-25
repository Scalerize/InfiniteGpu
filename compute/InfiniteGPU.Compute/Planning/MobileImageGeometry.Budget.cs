using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record MobileImageGeometry
{
    public long TransferBytes(int block)
    {
        if ((uint)block >= (uint)Blocks) throw new ArgumentOutOfRangeException(nameof(block));
        return block == Blocks - 1 ? 0 : checked((Mask == null ? 37L : 57L) + After(block).Elements * sizeof(float));
    }

    public long[] Workspace(long binaryBytes, int imagePixels = 0, bool features = false, int tile = int.MaxValue)
    {
        if (binaryBytes < 0 || imagePixels < 0) throw new ArgumentOutOfRangeException();
        checked
        {
            var bytes = new long[Blocks];
            long input = (long)Height * Width;
            var state = After(0);
            long stem = 3L * StemKernel * StemKernel * state.Rows;
            bytes[0] = binaryBytes + 8L * Math.Max(input, imagePixels) +
                (9L * input + 3L * state.Elements + stem) * sizeof(float);
            for (int i = 0; i < Units.Length; ++i)
            {
                var unit = Units[i];
                var output = Reduce(state, unit.Stride, unit.Channels, unit.Padding);
                long expanded = (long)output.Rows * unit.Expanded;
                long before = unit.Projection == MobileProjection.Inverted ? (long)state.Rows * unit.Expanded : state.Elements;
                bool grouped = unit.Projection is MobileProjection.Inverted or MobileProjection.Separable;
                // The fallback im2col path is per group. Include a padded copy for
                // asymmetric stride-two convolutions and the squeeze gate vectors.
                long scratch = (long)unit.Kernel * unit.Kernel * output.Rows * (grouped ? 1 : state.Channels);
                long gate = 3L * (unit.Expanded + (long)unit.Squeeze);
                long padding = unit.Padding != ImagePadding.Centered && unit.Stride > 1
                    ? ((long)state.Height + unit.Kernel) * ((long)state.Width + unit.Kernel) *
                        (grouped ? unit.Expanded : state.Channels)
                    : 0;
                long branch = state.Elements + Math.Max(3 * before, before + padding + expanded + scratch);
                long reduce = state.Elements + 3 * expanded + gate + 2 * output.Elements;
                bytes[i + 1] = Math.Max(branch, reduce) * sizeof(float);
                state = output;
            }
            if (OmitHead)
            {
                bytes[^1] = Math.Max(bytes[^1], FeatureMatrixFile.Workspace(state.Elements, state.Channels, 2));
                return bytes;
            }
            if (Mask != null)
            {
                bytes[^1] = features ? FeatureMatrixFile.Workspace(state.Elements, state.Channels, 2) :
                    Mask.Workspace(state, tile, imagePixels);
                return bytes;
            }
            long final = (long)(PoolFirst ? 1 : state.Rows) * Features;
            bytes[^1] = (2 * state.Elements + 3 * final + 4L * Classes) * sizeof(float);
            if (features || Classes == 0)
                bytes[^1] = Math.Max(bytes[^1], PoolFirst ? FeatureMatrixFile.Workspace(state.Elements, state.Channels, 2) :
                    state.Elements * sizeof(float) + FeatureMatrixFile.Workspace(final, Features, 3));
            return bytes;
        }
    }
}
