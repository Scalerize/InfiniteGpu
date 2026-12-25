using System.Buffers.Binary;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(324, false)]
    [InlineData(1407, false)]
    [InlineData(0, true)]
    [InlineData(324, true)]
    [InlineData(1407, true)]
    public Task RowsRespectCapacityBoundariesAndHideTheRequestedVocabulary(int spare, bool tied) =>
        CheckVocabularyRows(spare, tied, false, false);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task OnlyReuseSharedVocabularyOnTheWorkerWithTheHead(bool returns) =>
        CheckVocabularyRows(324, true, true, returns);

    private async Task CheckVocabularyRows(int spare, bool tied, bool leaderOnly, bool returns)
    {
        var (manifest, data) = PhaseFixture(tied);
        var job = manifest.Stage.Workload with { SliceWeightRows = true, ReturnToEmbedding = returns };
        var stage = manifest.Stage with { Workload = job };
        var shape = stage.Config.Shape;
        if (leaderOnly)
        {
            stage = stage with { Layers = new(0, stage.Layers.Count - 1) };
            var names = WeightLayout.ForStage(shape, stage.Layers, returns).Select(t => t.Name)
                .ToHashSet(StringComparer.Ordinal);
            manifest = manifest with { Weights = manifest.Weights.Where(t => names.Contains(t.Slice.Name)).ToArray() };
        }
        manifest = manifest with { Stage = stage };
        bool reuse = tied && (!leaderOnly || returns);
        long minimum = PipelinePlanner.DiskBytes(shape, job, stage.Layers);
        Assert.Throws<IOException>(() => new WeightPhasePlan(stage, minimum - 1));
        long capacity = minimum + spare;
        var plan = new WeightPhasePlan(stage, capacity);
        Assert.True(plan.FixedBytes + plan.LargestBytes <= capacity);
        var directory = Target(0);
        using var cache = new TensorCache(_directory, capacity);
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, data)));
        using var hub = new HubClient(handler);
        var host = await cache.OpenPhasesAsync(hub, manifest, Memory, directory, default);
        Assert.Equal(plan.Count, host.Count);
        using var source = new PhasedWeights(directory, stage, host.Capacity, (i, ct) =>
        {
            host.LoadAsync(i, ct).GetAwaiter().GetResult();
            var interval = plan.Find(i);
            var active = SafeTensorArchive.ReadPhase(directory, interval.Shapes(i));
            long bytes = active.Tensors.Sum(t => t.Length);
            Assert.Equal(interval.HeightAt(i) * interval.Stride, bytes);
            Assert.True(plan.FixedBytes + bytes + CachedBytes() <= capacity);
        });

        var vocabulary = plan.Intervals.First(p => p.Rows == 47);
        var slice = manifest.Weights.Single(w => w.Slice.Name == vocabulary.Tensor.Name).Slice;
        using var reader = source.Projection(vocabulary.Tensor, null)!;
        var indexed = Assert.IsAssignableFrom<IIndexedMatrixRows>(reader);
        var expected = Enumerable.Range(vocabulary.First, vocabulary.Count).Select(i =>
        {
            long start = slice.Offset + vocabulary.StartRow(i) * vocabulary.Stride;
            return (start, start + vocabulary.HeightAt(i) * vocabulary.Stride - 1);
        }).ToArray();
        if (reuse) Array.Reverse(expected);
        foreach (int[] tokens in new int[][] { [46, 0, 1, 1, 4, 36, 0], [1], [46, 46, 46], [] })
        {
            handler.Requests.Clear();
            var rows = new float[tokens.Length * reader.Columns];
            indexed.Gather(tokens, rows, default);
            Assert.Equal(expected, handler.Requests.ToArray());
            for (int t = 0; t < tokens.Length; t++)
                AssertRow(data, slice, tokens[t], rows.AsSpan(t * reader.Columns, reader.Columns));
        }
        // A projection consumes all rows in their original order. Only a stage
        // owning both ends reuses its last interval on the subsequent lookup.
        reader.ReadRows(0, reader.Rows, new float[reader.Rows * reader.Columns], default);
        handler.Requests.Clear();
        var firstRow = new float[reader.Columns];
        indexed.Gather([0], firstRow, default);
        Assert.Equal(expected.Skip(reuse ? 1 : 0), handler.Requests.ToArray());
        AssertRow(data, slice, 0, firstRow);
        handler.Requests.Clear();
        Assert.Throws<ArgumentException>(() => indexed.Gather([47], new float[reader.Columns], default));
        Assert.Empty(handler.Requests);

        foreach (var matrix in plan.Intervals)
        {
            using var projection = source.Projection(matrix.Tensor, null)!;
            var original = manifest.Weights.Single(w => w.Slice.Name == matrix.Tensor.Name).Slice;
            var decoded = new float[(projection.Rows - 1) * projection.Columns];
            projection.ReadRows(1, projection.Rows - 1, decoded, default);
            for (int row = 1; row < projection.Rows; row++)
                AssertRow(data, original, row, decoded.AsSpan((row - 1) * projection.Columns, projection.Columns));
        }
        Assert.Equal(host.Transfer.AssignedBytes, host.Transfer.DownloadedBytes + host.Transfer.ReusedBytes);
    }

    private static void AssertRow(byte[] data, WeightSlice tensor, int row, ReadOnlySpan<float> values)
    {
        for (int col = 0; col < values.Length; col++)
        {
            int offset = checked((int)tensor.Offset + (row * values.Length + col) * 2);
            uint value = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
            Assert.Equal(value << 16, BitConverter.SingleToUInt32Bits(values[col]));
        }
    }
}
