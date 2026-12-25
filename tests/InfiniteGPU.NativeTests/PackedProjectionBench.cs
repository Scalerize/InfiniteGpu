using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

/// <summary>Compare two paths over the same file ranges. A view suppresses the optional
/// matrix-vector shortcut while preserving the original storage order.</summary>
internal static class PackedProjectionBench
{
    internal static void Run(string path, int repeats, int threads, int batch)
    {
        if (repeats < 3 || threads < 1) throw new ArgumentOutOfRangeException(nameof(repeats));
        if (batch < 1) throw new ArgumentOutOfRangeException(nameof(batch));
        set_num_threads(threads);
        using var guard = no_grad();
        using var process = Process.GetCurrentProcess();
        var archive = new SafeTensorArchive(path);
        var config = DecoderConfig.Read(path, archive: archive);
        var shapes = WeightLayout.ForStage(config.Shape, new(0, 1), false)
            .Where(s => s.Packing != null && s.Dimensions.Length == 2)
            .DistinctBy(s => (s.Dimensions[0], s.Dimensions[1], s.Packing)).ToArray();
        if (shapes.Length == 0) throw new InvalidDataException("This checkpoint contains no grouped matrices.");
        foreach (var shape in shapes)
        {
            using var scope = NewDisposeScope();
            using IMatrixRows rows = shape.Packing!.Value.Channels ? new ChannelMatrixRows(shape, archive) :
                new BlockMatrixReader(BlockMatrix.Grouped(shape, archive));
            var random = new Random(5263);
            int k = rows.Transposed ? rows.Rows : rows.Columns;
            var input = tensor(Enumerable.Range(0, checked(batch * k))
                .Select(_ => random.NextSingle() - .5f).ToArray()).view(batch, k);
            var baseline = new FrozenMatrix(new WithoutShortcut(rows), false);
            var optimized = new FrozenMatrix(rows, false);
            var expected = Evaluate(baseline);
            var actual = Evaluate(optimized);
            var relative = GgmlBench.Relative(actual, expected);
            var ms = GgmlBench.MedianMilliseconds([() => Execute(baseline), () => Execute(optimized)], repeats);
            process.Refresh();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                shape.Name, rows.Rows, rows.Columns, rows.Transposed, shape.Packing, threads, repeats, batch,
                wide = Vector512.IsHardwareAccelerated, directCapacity = (rows as IMatrixVector)?.MaxBatch, relative,
                peakWorkingBytes = process.PeakWorkingSet64, peakCommit = process.PeakPagedMemorySize64,
                tileMs = ms[0], directMs = ms[1], speedup = ms[0] / ms[1]
            }));

            float[] Evaluate(FrozenMatrix matrix)
            {
                using var lifetime = NewDisposeScope();
                var result = matrix.Project(input, null, default, null, null);
                return MemoryMarshal.Cast<byte, float>(result.bytes).ToArray();
            }

            void Execute(FrozenMatrix matrix)
            {
                using var lifetime = NewDisposeScope();
                _ = matrix.Project(input, null, default, null, null);
            }
        }
    }

    private sealed class WithoutShortcut(IMatrixRows inner) : IMatrixRows
    {
        public int Rows => inner.Rows;
        public int Columns => inner.Columns;
        public bool Transposed => inner.Transposed;
        public float? ActivationScale => inner.ActivationScale;
        public void ReadRows(int first, int count, Span<float> target, CancellationToken cancellation) =>
            inner.ReadRows(first, count, target, cancellation);
        public void Dispose() { }
    }
}
