using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;
using static InfiniteGPU.HubTests.GgmlFixture;

namespace InfiniteGPU.HubTests;

public sealed partial class GgmlVectorTests
{
    [Theory]
    [InlineData(GgmlType.Q2_K)]
    [InlineData(GgmlType.Q4_K)]
    [InlineData(GgmlType.Q4_0)]
    public void ReorderedBitPlanesPreserveFp32ActivationsWithinTheirTile(GgmlType type)
    {
        if (!GgmlTableLayout.Supports(type)) return;
        int lanes = GgmlTableLayout.Lanes;
        foreach (int columns in new[] { 256, 768, 2048 })
        {
            var random = new Random(136 + columns);
            var layout = new GgmlTableLayout(type, 3 * lanes, columns);
            int bytes = checked((int)layout.Bytes);
            Assert.Equal(layout, layout.Within(bytes));
            Assert.Equal(2 * lanes, layout.Within(bytes - 1).Rows);
            Assert.Equal(0, layout.Within(0).Rows);
            var buffer = Enumerable.Repeat((byte)0xab, bytes + 26).ToArray();
            Assert.Throws<ArgumentException>(() => new GgmlTable(layout, buffer.AsSpan(0, bytes - 1)));
            var block = GgmlBlock.For(type);
            var packed = new byte[layout.Rows * (int)block.RowBytes(columns)];
            var original = new float[layout.Rows * columns];
            for (int i = 0; i < original.Length / block.Elements; ++i)
                Pack(type, random, packed.AsSpan(i * block.Bytes, block.Bytes), original.AsSpan(i * block.Elements, block.Elements));
            var table = new GgmlTable(layout, buffer.AsSpan(13, bytes));
            table.Pack(packed);
            for (int pass = 0; pass < 3; pass++)
            {
                var input = Enumerable.Range(0, columns).Select(_ => random.NextSingle() - .5f).ToArray();
                var result = new float[layout.Rows];
                table.Project(input, result);
                for (int row = 0; row < layout.Rows; ++row)
                {
                    double exact = 0;
                    for (int k = 0; k < columns; k++) exact += (double)original[row * columns + k] * input[k];
                    Assert.InRange(Math.Abs(exact - result[row]), 0, 1e-5 * Math.Max(1, Math.Abs(exact)));
                }
            }
            Assert.All(buffer[..13], b => Assert.Equal(0xab, b));
            Assert.All(buffer[^13..], b => Assert.Equal(0xab, b));
            Assert.Throws<OperationCanceledException>(() => new GgmlTable(layout, buffer).Pack(packed, new(true)));
            Assert.Throws<OperationCanceledException>(() => new GgmlTable(layout, buffer)
                .Project(new float[columns], new float[layout.Rows], new(true)));
        }
    }

    [Fact]
    public void ALookupMustPayForAllPreparationBeforeTheLastRequestedStep()
    {
        Assert.False(GgmlProjectionWorkspace.Amortizes(0, 0, int.MaxValue));
        Assert.False(GgmlProjectionWorkspace.Amortizes(100, 300, 3));
        Assert.True(GgmlProjectionWorkspace.Amortizes(100, 300, 4));
        Assert.False(GgmlProjectionWorkspace.Amortizes(long.MaxValue, 0, 0));
        Assert.True(GgmlProjectionWorkspace.Amortizes(long.MaxValue, long.MaxValue, 2));
    }

    [Fact]
    public void ColdProbeOnlyChargesRowsInsideTheTransferTile()
    {
        const GgmlType type = GgmlType.Q4_0;
        const int rows = 256, columns = 512;
        int budget = checked((int)new GgmlTableLayout(type, rows, columns).Bytes);
        var workspace = new GgmlProjectionWorkspace(budget, 128, 1e-5);
        long millisecond = System.Diagnostics.Stopwatch.Frequency / 1000;
        Assert.False(workspace.WorthProbing(type, rows, columns, 0));
        Assert.False(workspace.WorthProbing(type, rows, columns, millisecond / 10));
        Assert.True(workspace.WorthProbing(type, rows, columns, 2 * millisecond));
        Assert.False(workspace.WorthProbing(type, rows * 8, columns, 2 * millisecond));
    }

    [Fact]
    public void OnlyLongStreamedCpuPrecisionJobsCanReuseTheTransferTile()
    {
        var shape = new TransformerShape(4, 512, 2048, 8, 4, 64, 32000, 4096, true, false, 10000, 1e-5)
        {
            Storage = new DecoderStorage([(byte)GgmlType.Q4_K], false)
        };
        var job = new Workload(256, 128, Frames: 128) { StreamWeights = true };
        Assert.Null(GgmlProjectionWorkspace.Create(shape, job with { Frames = 1 }));
        Assert.Null(GgmlProjectionWorkspace.Create(shape, job with { Frames = 32 }));
        Assert.Null(GgmlProjectionWorkspace.Create(shape, job with { ContextTokens = 12, ChunkTokens = 12 }));
        Assert.Null(GgmlProjectionWorkspace.Create(shape, job with { WeightBytes = 2 }));
        Assert.Null(GgmlProjectionWorkspace.Create(shape, job with { StreamWeights = false }));
        Assert.Null(GgmlProjectionWorkspace.Create(shape, job with { MatrixRelativeTolerance = 0 }));
        Assert.Null(GgmlProjectionWorkspace.Create(shape, job with { AdapterRank = 4 }));
        Assert.Null(GgmlProjectionWorkspace.Create(shape with { Storage = null }, job));
        Assert.Equal(GgmlTableLayout.Supports(GgmlType.Q4_K), GgmlProjectionWorkspace.Create(shape, job) != null);
    }

    [Fact]
    public void OneBoundedWorkspaceHandlesMultipleReadersAndUncachedTailRows()
    {
        const GgmlType type = GgmlType.Q2_K;
        if (!GgmlTableLayout.Supports(type)) return;
        int rows = 257;
        const int columns = 2048;
        var random = new Random(628);
        var block = GgmlBlock.For(type);
        int stride = (int)block.RowBytes(columns);
        var packed = new byte[stride * rows];
        var original = new float[rows * columns];
        for (int i = 0; i < original.Length / block.Elements; ++i)
            Pack(type, random, packed.AsSpan(i * block.Bytes, block.Bytes), original.AsSpan(i * block.Elements, block.Elements));
        int budget = checked((int)new GgmlTableLayout(type, 128, columns).Bytes);
        var shared = new GgmlProjectionWorkspace(budget, 100000, 1e-5);
        var strict = new GgmlProjectionWorkspace(budget, 100000, 1e-30);
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, packed);
            var slice = new WeightSlice("a", path, 0, packed.Length, "U8", [rows, stride]);
            using var first = new GgufMatrixRows(slice, type, shared);
            using var second = new GgufMatrixRows(slice, type, shared);
            using var fallback = new GgufMatrixRows(slice, type, strict);
            var result = new float[rows];
            var reference = new float[rows];
            for (int pass = 0; pass < GgmlProjectionWorkspace.WarmCalls + 4; ++pass)
            {
                var input = Enumerable.Range(0, columns).Select(_ => random.NextSingle() - .5f).ToArray();
                GgmlVector.Multiply(type, packed, input, reference);
                Assert.True(fallback.TryMultiply(input, result, default));
                Assert.Equal(reference, result);
                foreach (var reader in new[] { first, second })
                {
                    Assert.True(reader.TryMultiply(input, result, default));
                    for (int i = 0; i < rows; ++i)
                        Assert.InRange(Math.Abs(reference[i] - result[i]), 0, i < reader.PreparedRows ? 1e-5f : 0f);
                }
                Assert.InRange(shared.UsedBytes, 0, budget);
                Assert.Equal(0, strict.UsedBytes);
            }
            Assert.True(first.PreparedRows + second.PreparedRows <= 128);
            Assert.Equal(original[^columns..], ReadLast(first, rows, columns));
        }
        finally { File.Delete(path); }

        static float[] ReadLast(GgufMatrixRows matrix, int rows, int columns)
        {
            var row = new float[columns];
            matrix.ReadRows(rows - 1, 1, row, default);
            return row;
        }
    }
}
