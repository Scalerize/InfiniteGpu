using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

internal static partial class MixedPrecisionChecks
{
    private static void BenchmarkHead(string path, int batch, int repeats)
    {
        if (batch < 1 || repeats < 3) throw new ArgumentOutOfRangeException(nameof(batch));
        set_num_threads(1);
        using var scope = NewDisposeScope();
        var archive = new SafeTensorArchive(path);
        var config = DecoderConfig.Read(path, archive: archive);
        var shape = config.Shape;
        string head = shape.Hybrid?.Head ?? (shape.Tied ? WeightLayout.Tokens(shape) : shape.HeadName);
        var tensorShape = WeightLayout.ForStage(shape, new(0, shape.Layers), false)
            .Single(t => !t.Auxiliary && (t.Packing?.LogicalName(t.Name) ?? t.Name) == head);
        var matrix = tensorShape.Packing is { Channels: false }
            ? BlockMatrix.Grouped(tensorShape, archive) : new BlockMatrixIndex(archive.Tensors).For(head)
              ?? throw new InvalidDataException("A row-packed vocabulary is required.");
        using var source = new BlockMatrixReader(matrix);
        var plain = new MatrixOnly(source, true);
        int tile = VocabularyTiles.Columns(source.Rows, source.Columns, batch);
        using var generator = new Generator(9785, CPU);
        var input = randn([batch, source.Columns], generator: generator);
        int[] labels = Enumerable.Range(0, batch)
            .Select(i => (int)((long)i * (source.Rows - 1) / Math.Max(1, batch - 1))).ToArray();
        (double, double)? scale = config.Gated is { } gated
            ? (gated.OutputMultiplier, gated.FinalLogitSoftcapping)
            : shape.Residuals?.FinalCap is { } cap ? (1, cap) : null;

        var reference = Project(plain);
        var windowed = Project(source);
        if (reference.Loss != windowed.Loss || !reference.Gradient.bytes.SequenceEqual(windowed.Gradient.bytes))
            throw new ArithmeticException("Read-ahead changed the output loss or gradient.");
        var times = GgmlBench.MedianMilliseconds(
            [() => Project(plain).Gradient.Dispose(), () => Project(source).Gradient.Dispose()], repeats);
        using var process = Process.GetCurrentProcess();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            head, batch, tile, repeats, source.Rows, source.Columns, matrix.Bytes, reference.Loss,
            tileMs = times[0], windowMs = times[1], speedup = times[0] / times[1],
            peakCommit = process.PeakPagedMemorySize64
        }));

        (double Loss, Tensor Gradient) Project(IMatrixRows rows) =>
            TiledHead.LossAndGradient(rows, input, labels, .3125, default, scale);
    }
}
