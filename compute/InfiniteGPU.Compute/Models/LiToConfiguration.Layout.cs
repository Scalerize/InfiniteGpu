using System.Globalization;
using System.Text;

namespace InfiniteGPU.Compute.Models;

public sealed partial record LiToConfiguration
{
    // One score tile occupies at most as many floats as the paired keys and values.
    public LiToTiles Tiles(int prefillChunkTokens)
    {
        if (prefillChunkTokens < 1) throw new ArgumentOutOfRangeException(nameof(prefillChunkTokens));
        int voxel = Math.Min(prefillChunkTokens, checked(2 * (VoxelAttention / VoxelHeads)));
        int point = Math.Min(prefillChunkTokens, checked(2 * (PointWidth / PointHeads)));
        return new(voxel, point);
    }

    public int CellLimit(int maxOutputMiB)
    {
        if (maxOutputMiB < 1) throw new ArgumentOutOfRangeException(nameof(maxOutputMiB));
        var budget = (long)maxOutputMiB << 20;
        var available = Math.Max(0, budget - VertexHeader(0).Length);
        var cells = (int)Math.Min(GridCells, available / VertexBytes / Expansion);
        while (cells > 0 && FileLength(cells) > budget) --cells;
        return cells;
    }

    public long OutputBytes(int maxOutputMiB) => FileLength(CellLimit(maxOutputMiB));

    private long FileLength(int cells) =>
        checked(VertexHeader(cells * Expansion).Length + (long)cells * Expansion * VertexBytes);

    // All fields are ASCII, so header.Length gives the precise number of bytes at a stage boundary.
    public string VertexHeader(int vertices)
    {
        var text = new StringBuilder("ply\nformat binary_little_endian 1.0\nelement vertex ")
            .Append(vertices.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var name in (ReadOnlySpan<string>)["x", "y", "z", "nx", "ny", "nz"])
            text.Append("property float ").Append(name).Append('\n');
        Fields("f_dc", 3);
        Fields("f_rest", checked((Harmonics - 1) * 3));
        text.Append("property float opacity\n");
        Fields("scale", 3);
        Fields("rot", 4);
        return text.Append("end_header\n").ToString();

        void Fields(string name, int count)
        {
            for (int i = 0; i < count; ++i)
                text.Append("property float ").Append(name).Append('_').Append(i.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
    }

    /// <summary>Upper bound on a single IGPA frame, including dimensions and the activation header.
    /// The output budget bounds the number of live voxels before any point feature is allocated.</summary>
    public long TransferBytes(int block, int maxOutputMiB = int.MaxValue)
    {
        if ((uint)block >= (uint)BlockCount) throw new ArgumentOutOfRangeException(nameof(block));
        if (block == BlockCount - 1) return 0;
        checked
        {
            long bytes = 9 + 4; // IGPA header, frame tensor count
            static long Tensor(int rank, long n) => checked(8L + rank * 4 + n * 4);
            if (block < BlockCount - 2) bytes += Tensor(2, (long)NumLatent * DimLatent);
            if (block < VoxelBlocks - 1)
                return bytes + Tensor(2, (long)NumLatent * VoxelWidth) + Tensor(2, (long)QueryCount * VoxelWidth);
            if (block == VoxelBlocks - 1)
                return bytes + Tensor(4, (long)QueryCount * VoxelChannels);
            if (block < PointStart - 1)
                return bytes + Tensor(4, Grid(block - VoxelBlocks).OutputElements);
            int cells = Math.Max(1, CellLimit(maxOutputMiB));
            bytes += Tensor(1, cells); // occupied cell indices
            if (block >= PointStart) bytes += Tensor(2, (long)cells * PointWidth);
            return bytes;
        }
    }

    /// <summary>FP32 workspace distinct from the host, weights, optional matrix cache and on-disk frames.</summary>
    public long WorkspaceBytes(int block, int maxOutputMiB = int.MaxValue, int prefillChunkTokens = int.MaxValue)
    {
        if ((uint)block >= (uint)BlockCount) throw new ArgumentOutOfRangeException(nameof(block));
        var tiles = Tiles(prefillChunkTokens);
        checked
        {
            long tokens = (long)NumLatent * DimLatent;
            if (block < VoxelBlocks)
            {
                long states = ((long)QueryCount + NumLatent) * VoxelWidth + tokens;
                long keys = (long)NumLatent * VoxelAttention;
                long self = (long)QueryCount * VoxelAttention;
                // Both the native fused path and the SDPA math fallback fit, including the score and softmax tiles.
                long cross = 2 * keys + Math.Max(Math.Max(keys, (long)NumLatent * VoxelWidth),
                    2L * tiles.Voxel * NumLatent * VoxelHeads);
                long attention = 3 * self + Math.Max(2 * self, 2L * tiles.Voxel * QueryCount * VoxelHeads);
                long dense = tiles.Dense * Math.Max(8L * VoxelWidth + 4L * VoxelAttention + 2L * VoxelMlpWidth,
                    16L * VoxelFrequencies + VoxelWidth);
                long final = (long)QueryCount * (VoxelWidth + (long)VoxelChannels);
                return (states + Math.Max(final, Math.Max(cross, attention) + dense)) * sizeof(float);
            }
            if (block < PointStart)
            {
                var grid = Grid(block - VoxelBlocks);
                int depth = SlabDepth(grid.InputSize, prefillChunkTokens);
                int channels = block == VoxelBlocks ? Math.Max(grid.InputChannels, VoxelChannels) : grid.InputChannels;
                long plane = (long)channels * grid.InputSize * grid.InputSize;
                // Account for im2col, normalization over physical cells, a padded halo and its
                // contiguous copy, plus the output slab. Upsampling has no input normalization.
                long copies = grid.Upsample ? 2 : 3;
                long slab = plane * (27L * depth + copies * (depth + 2L)) + depth * (grid.OutputElements / grid.InputSize);
                // A residual writes the second projection into the consumed input. A sub-voxel
                // convolution scatters each output slab directly into the final spatial layout.
                long active = grid.InputElements + grid.OutputElements;
                if (block == VoxelBlocks) active += (long)QueryCount * VoxelChannels;
                if (block == PointStart - 1) active += 6L * GridCells;
                return (tokens + active + slab) * sizeof(float);
            }

            long cells = Math.Max(1, CellLimit(maxOutputMiB));
            long pointState = cells * PointWidth;
            if (block == BlockCount - 1)
            {
                long heads = tiles.Point * (PointWidth * 8L + HeadMlpWidth * 3L +
                    Expansion * (10L + ColourWidth + VertexBytes / 4));
                return (pointState + cells * 4 + heads) * sizeof(float);
            }
            int perAxis = (int)Math.Min(GridSize, Math.Ceiling(WindowSize * GridSize / 2.0));
            long largest = Math.Min(Cube(perAxis), cells);
            long rows = Math.Max(largest, tiles.Point);
            long global = 2L * NumLatent * PointWidth + NumLatent * Math.Max(Math.Max(2L * DimLatent, PointWidth),
                2L * tiles.Point * PointHeads);
            long local = 2L * tiles.Point * PointHeads * largest + rows * 8 * PointWidth;
            long scratchPoints = Math.Max(global, local) + tiles.Dense * Math.Max(16L * PointFrequencies,
                12L * PointWidth + 3L * Math.Max(HeadMlpWidth, PointMlpWidth));
            // IGPA reads directly into the single contiguous point state and validates it in place.
            // Account separately for both permutations, positions and the managed window indices.
            int bins = (int)Math.Min(GridSize, Math.Ceiling(2.0 / WindowSize) + 1);
            long groups = Math.Min(cells, Cube(bins));
            long plans = 16 * cells + 128 * groups;
            return (tokens + pointState + plans + scratchPoints) * sizeof(float);
        }
    }

    // Convolve depth slabs including a one-plane halo on either side. An im2col fallback has
    // bounded scratch even on processors without native channels-last 3D kernels.
    public int SlabDepth(int size, int prefillChunkTokens)
    {
        if (size < 1 || prefillChunkTokens < 1) throw new ArgumentOutOfRangeException();
        return Math.Max(1, Math.Min(Math.Min(size, Resolution / 4), prefillChunkTokens / size));
    }
}

public readonly record struct LiToTiles(int Voxel, int Point)
{
    public int Dense => Math.Max(Voxel, Point);
}
