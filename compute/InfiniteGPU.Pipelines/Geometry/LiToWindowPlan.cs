using System.Runtime.InteropServices;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Geometry;

/// <summary>Rows in one window can attend to each other. Pack windows of the same length
/// together and reuse the grouping for every layer with the same shift. No padding or masks.</summary>
internal sealed class LiToWindowPlan
{
    internal readonly record struct Batch(int First, int Windows, int Length)
    {
        public int Rows => checked(Windows * Length);
    }

    public Tensor Order { get; }
    public IReadOnlyList<Batch> Batches { get; }

    internal LiToWindowPlan(Tensor positions, float width, bool shifted, int tile)
    {
        var xyz = MemoryMarshal.Cast<byte, float>(positions.bytes);
        int n = checked((int)positions.size(0));
        float shift = shifted ? width / 2 : 0;
        int Key(float x) => checked((int)MathF.Floor((x + shift) / width));
        var bins = new Dictionary<(int X, int Y, int Z), List<int>>();
        for (int i = 0; i < n; ++i)
        {
            var key = (Key(xyz[i * 3]), Key(xyz[i * 3 + 1]), Key(xyz[i * 3 + 2]));
            if (!bins.TryGetValue(key, out var cells)) bins.Add(key, cells = []);
            cells.Add(i);
        }

        Order = empty([n], ScalarType.Int64);
        var order = MemoryMarshal.Cast<byte, long>(Order.bytes);
        var batches = new List<Batch>();
        int cursor = 0;
        foreach (var group in bins.Values.GroupBy(points => points.Count))
        {
            int length = group.Key;
            int first = cursor;
            int maxWindows = Math.Max(1, tile / length);
            foreach (var window in group)
                foreach (int i in window)
                    order[cursor++] = i;
            while (first < cursor)
            {
                int count = Math.Min(maxWindows, (cursor - first) / length);
                var batch = new Batch(first, count, length);
                batches.Add(batch);
                first += batch.Rows;
            }
        }
        Batches = batches;
    }

    // The voxel network uses Z,Y,X feature order. Occupancy indices instead flatten X,Y,Z.
    // In both cases each logical axis spans the centres of cells in [-1,1].
    internal static Tensor Centres(int side, int rows, Tensor? indices = null)
    {
        var output = empty([rows, 3], ScalarType.Float32);
        var coordinates = MemoryMarshal.Cast<byte, float>(output.bytes);
        ReadOnlySpan<int> occupied = indices is null ? [] : MemoryMarshal.Cast<byte, int>(indices.bytes);
        float centre = 2f / side;
        for (int i = 0; i < rows; ++i)
        {
            int index = indices is null ? i : occupied[i];
            coordinates[i * 3] = (index / side / side + .5f) * centre - 1;
            coordinates[i * 3 + 1] = (index / side % side + .5f) * centre - 1;
            coordinates[i * 3 + 2] = (index % side + .5f) * centre - 1;
        }
        return output;
    }
}
