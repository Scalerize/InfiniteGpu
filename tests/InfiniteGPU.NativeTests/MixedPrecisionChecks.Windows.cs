using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

internal static partial class MixedPrecisionChecks
{
    // Compare the same physical rows with the same FP32 destination tile and ISA.
    // Avoid mixing changes in BLAS writeback or multiplication into this read benchmark.
    private static void BenchmarkWindows(string path, int repeats)
    {
        if (repeats < 3) throw new ArgumentOutOfRangeException(nameof(repeats));
        var archive = new SafeTensorArchive(path);
        var config = DecoderConfig.Read(path, archive: archive);
        var index = new BlockMatrixIndex(archive.Tensors);
        var shapes = WeightLayout.ForStage(config.Shape, new(0, config.NumHiddenLayers), false);
        var seen = new HashSet<(int Rows, int Columns, BlockEncoding Format, GroupedPacking? Packing)>();
        foreach (var shape in shapes.Where(s => s.Dimensions.Length == 2))
        {
            var matrix = shape.Packing is { Channels: false }
                ? BlockMatrix.Grouped(shape, archive) : index.For(shape.Name);
            if (matrix == null || !seen.Add((matrix.Rows, matrix.Columns, matrix.Encoding, matrix.Packing))) continue;
            using var reader = new BlockMatrixReader(matrix);
            CompareWindows(reader, shape.Name, matrix.Encoding.ToString(), repeats);
        }
    }

    private static void CompareWindows(BlockMatrixReader source, string name, string encoding, int repeats)
    {
        int rows = source.Rows, columns = source.Columns;
        int tile = Math.Min(rows, Math.Max(1, PipelinePlanner.ConversionBufferBytes / sizeof(float) / columns));
        if (tile == rows) return;
        var target = new float[checked(tile * columns)];
        int fills;
        using (var witness = PackedRowWindow.Open(source, 0, rows, tile))
        {
            if (witness == null) return;
            var expected = new float[target.Length];
            Visit(witness, expected);
            fills = witness.Fills;
        }
        int tiles = (rows - 1) / tile + 1;
        if (fills >= tiles) throw new InvalidDataException("The read window did not reduce the number of transfers.");
        var times = GgmlBench.MedianMilliseconds([() => Visit(source, null), Buffered], repeats);
        using var process = Process.GetCurrentProcess();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            name, encoding, rows, columns, repeats, tiles, fills, tileMs = times[0], windowMs = times[1],
            speedup = times[0] / times[1], peakWorkingBytes = process.PeakWorkingSet64, peakCommit = process.PeakPagedMemorySize64
        }));

        void Buffered()
        {
            using var window = PackedRowWindow.Open(source, 0, rows, tile) ?? throw new InvalidOperationException();
            Visit(window, null);
        }

        void Visit(IMatrixRows reader, float[]? expected)
        {
            for (int first = 0; first < rows;)
            {
                int n = Math.Min(tile, rows - first);
                var actual = target.AsSpan(0, n * columns);
                reader.ReadRows(first, n, actual, default);
                if (expected != null)
                {
                    var reference = expected.AsSpan(0, actual.Length);
                    source.ReadRows(first, n, reference, default);
                    if (!MemoryMarshal.AsBytes(actual).SequenceEqual(MemoryMarshal.AsBytes(reference)))
                        throw new ArithmeticException("Read-ahead changed a coefficient.");
                }
                first += n;
            }
        }
    }
}
