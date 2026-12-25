using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using Microsoft.Win32.SafeHandles;
using static TorchSharp.torch;

internal static partial class MixedPrecisionChecks
{
    private sealed class ScalarRows(WeightSlice tensor) : IMatrixRows
    {
        private readonly SafeFileHandle _file = File.OpenHandle(tensor.File, FileMode.Open,
            FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        public int Rows => (int)tensor.Dimensions[0];
        public int Columns => (int)tensor.Dimensions[1];

        public void ReadRows(int first, int count, Span<float> target, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (first < 0 || count < 0 || first > Rows - count || target.Length != (long)count * Columns)
                throw new ArgumentOutOfRangeException(nameof(count));
            var buffer = MemoryMarshal.AsBytes(target)[..checked(target.Length * sizeof(ushort))];
            TensorFile.ReadExactly(_file, buffer, checked(tensor.Offset + (long)first * Columns * sizeof(ushort)));
            var packed = MemoryMarshal.Cast<byte, ushort>(buffer);
            if (tensor.DType == "BF16")
                for (int i = target.Length - 1; i >= 0; --i) target[i] = BitConverter.Int32BitsToSingle(packed[i] << 16);
            else
                for (int i = target.Length - 1; i >= 0; --i) target[i] = (float)BitConverter.UInt16BitsToHalf(packed[i]);
        }

        public void Dispose() => _file.Dispose();
    }

    private static void CompareHalfRows(string path, int repeats)
    {
        if (repeats < 3) throw new ArgumentOutOfRangeException(nameof(repeats));
        set_num_threads(1);
        using var guard = inference_mode();
        var model = new SafeTensorArchive(path);
        var selected = model.Tensors.Where(t => (t.DType is "F16" or "BF16") &&
            t.Dimensions.Length == 2 && t.Name.EndsWith(".weight", StringComparison.Ordinal))
            .OrderByDescending(t => t.Length).DistinctBy(t => t.DType).ToArray();
        if (selected.Length == 0) throw new InvalidDataException("No dense half-precision matrix.");
        foreach (var matrix in selected)
        {
            int columns = checked((int)matrix.Dimensions[1]);
            int tile = Math.Max(1, PipelinePlanner.ConversionBufferBytes / sizeof(float) / columns);
            int rows = (int)Math.Min(matrix.Dimensions[0], 4L * tile + 1);
            var part = matrix with { Dimensions = [rows, columns], Length = (long)rows * columns * sizeof(ushort) };
            using var primary = new DenseMatrixRows(part);
            using var reference = new ScalarRows(part);
            var candidate = new MatrixOnly(primary);
            var baseline = new float[Math.Min(tile, rows) * columns];
            var result = new float[baseline.Length];
            Visit(primary, true);
            var reads = GgmlBench.MedianMilliseconds([() => Visit(reference, false), () => Visit(primary, false)], repeats);
            foreach (int batch in new[] { 1, 8 })
            {
                using var scope = NewDisposeScope();
                var input = empty(batch, columns, dtype: ScalarType.Float32, device: CPU);
                var random = new Random(3627);
                foreach (ref var value in MemoryMarshal.Cast<byte, float>(input.bytes)) value = random.NextSingle() - .5f;
                Tensor Apply(IMatrixRows reader) => TiledLinear.Project(reader, input, null, default);
                if (!Apply(reference).bytes.SequenceEqual(Apply(candidate).bytes))
                    throw new InvalidDataException("Half-precision conversion changed a projection.");
                // Use the same BLAS path for both readers. Also time the ordinary dense writer.
                var times = GgmlBench.MedianMilliseconds([() => Apply(reference).Dispose(),
                    () => Apply(candidate).Dispose(), () => Apply(primary).Dispose()], repeats);
                using var process = Process.GetCurrentProcess();
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    matrix.Name, matrix.DType, rows, columns, batch, repeats,
                    scalarReadMs = reads[0], simdReadMs = reads[1], scalarMs = times[0], simdMs = times[1],
                    workerMs = times[2], speedup = times[0] / times[1], peakCommit = process.PeakPagedMemorySize64
                }));
            }

            void Visit(IMatrixRows reader, bool compare)
            {
                for (int first = 0; first < rows; first += tile)
                {
                    int take = Math.Min(tile, rows - first);
                    var output = result.AsSpan(0, take * columns);
                    reader.ReadRows(first, take, output, default);
                    if (!compare) continue;
                    var expected = baseline.AsSpan(0, output.Length);
                    reference.ReadRows(first, take, expected, default);
                    if (!MemoryMarshal.AsBytes(output).SequenceEqual(MemoryMarshal.AsBytes(expected)))
                        throw new InvalidDataException("Half-precision conversion changed a coefficient.");
                }
            }
        }
    }
}
