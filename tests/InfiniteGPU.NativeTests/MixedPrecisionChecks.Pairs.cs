using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

internal static partial class MixedPrecisionChecks
{
    // Bypass the shortcut for the reference without changing activation quantization,
    // the file offsets or the precision used by the normal bounded projection.
    private sealed class MatrixOnly(IMatrixRows rows, bool includeScale = false) : IMatrixRows
    {
        public int Rows => rows.Rows;
        public int Columns => rows.Columns;
        public float? ActivationScale => includeScale ? rows.ActivationScale : null;
        public ActivationQuantization? Activation => includeScale ? rows.Activation : null;
        public void ReadRows(int first, int count, Span<float> target, CancellationToken ct) =>
            rows.ReadRows(first, count, target, ct);
        public void Dispose() { }
    }

    private static void MeasurePairs(string path, int repeats, int threads, int batch)
    {
        if (repeats < 3 || threads <= 0) throw new ArgumentOutOfRangeException(nameof(repeats));
        set_num_threads(threads);
        using var guard = inference_mode();
        var model = new SafeTensorArchive(path);
        var index = new BlockMatrixIndex(model.Tensors);
        var matrices = model.Tensors.Where(t => t.Name.Contains(".layers.", StringComparison.Ordinal))
            .Select(t => index.For(t.Name)).OfType<BlockMatrix>()
            .DistinctBy(m => (m.Rows, m.Columns, m.Encoding, m.InputScale != null)).ToArray();
        if (matrices.Length == 0)
        {
            var config = DecoderConfig.Read(path, archive: model);
            matrices = WeightLayout.ForStage(config.Shape, new(0, config.NumHiddenLayers), false)
                .Where(t => !t.Auxiliary && t.Packing is { Channels: false } && t.Dimensions.Length == 2 &&
                    t.Name.StartsWith(config.Shape.LayerPrefix, StringComparison.Ordinal))
                .Select(t => BlockMatrix.Grouped(t, model))
                .DistinctBy(m => (m.Rows, m.Columns, m.Encoding, m.Packing)).ToArray();
        }
        if (matrices.Length == 0) throw new InvalidDataException("Expected compressed layer projections.");
        foreach (var matrix in matrices)
        {
            using var scope = NewDisposeScope();
            using var reader = new BlockMatrixReader(matrix);
            var baseline = new MatrixOnly(reader);
            var random = new Random(5749);
            if (batch < 1) throw new ArgumentOutOfRangeException(nameof(batch));
            var raw = empty(batch, reader.Columns, dtype: ScalarType.Float32, device: CPU);
            foreach (ref var value in MemoryMarshal.Cast<byte, float>(raw.bytes)) value = random.NextSingle() - .5f;
            var input = TiledLinear.Activations(reader, raw);
            if (batch > reader.MaxBatch)
            {
                var plain = new MatrixOnly(reader, true);
                Tensor Project(IMatrixRows source) => TiledLinear.Project(source, raw, null, default);
                if (!Project(plain).bytes.SequenceEqual(Project(reader).bytes))
                    throw new ArithmeticException("The selected projection changed a coefficient.");
                if (reader.Rows > 2)
                {
                    var bias = empty(reader.Rows, dtype: ScalarType.Float32, device: CPU);
                    foreach (ref var v in MemoryMarshal.Cast<byte, float>(bias.bytes)) v = random.NextSingle() - .5f;
                    var strided = raw.t().contiguous().t();
                    foreach (var features in new[] { raw, strided })
                    {
                        Tensor Range(IMatrixRows source) =>
                            TiledLinear.Project(source, features, bias, default, 1, reader.Rows - 2);
                        if (!Range(plain).bytes.SequenceEqual(Range(reader).bytes))
                            throw new ArithmeticException("The projection changed a biased row range.");
                    }
                }
                var elapsed = GgmlBench.MedianMilliseconds([() => Project(plain).Dispose(), () => Project(reader).Dispose()], repeats);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    matrix.Values.Name, matrix.Rows, matrix.Columns, encoding = matrix.Encoding.ToString(),
                    batch, threads, repeats, tileMs = elapsed[0], projectionMs = elapsed[1], speedup = elapsed[0] / elapsed[1]
                }));
                continue;
            }
            var single = new float[batch * reader.Rows];
            var pair = new float[single.Length];
            if (!Together())
            {
                Console.WriteLine("Direct paired projection unavailable.");
                return;
            }
            Separate();
            var expected = MemoryMarshal.Cast<byte, float>(Tiled().bytes).ToArray();
            if (!pair.AsSpan().SequenceEqual(single)) throw new InvalidDataException("Batch changed a direct product.");
            var actual = TiledLinear.Project(reader, raw, null, default);
            if (!MemoryMarshal.Cast<byte, float>(actual.bytes).SequenceEqual(pair))
                throw new InvalidDataException("The selected projection does not match the direct batch.");
            double error = GgmlBench.Relative(pair, expected);
            double[] ms = GgmlBench.MedianMilliseconds([() => Tiled().Dispose(), Separate, () => Together()], repeats);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                matrix.Values.Name, matrix.Rows, matrix.Columns, encoding = matrix.Encoding.ToString(),
                batch, threads, repeats, wide = Vector512.IsHardwareAccelerated, error,
                tileMs = ms[0], splitMs = ms[1], pairMs = ms[2], speedup = ms[0] / ms[2]
            }));

            Tensor Tiled() => TiledLinear.Project(baseline, input, null, default);

            void Separate()
            {
                var values = MemoryMarshal.Cast<byte, float>(input.bytes);
                for (int i = 0; i < batch; i++)
                    if (!reader.TryMultiply(values.Slice(i * reader.Columns, reader.Columns),
                        single.AsSpan(i * reader.Rows, reader.Rows), default)) throw new InvalidOperationException();
            }

            bool Together() => reader.TryMultiply(MemoryMarshal.Cast<byte, float>(input.bytes), pair, default);
        }
    }
}
