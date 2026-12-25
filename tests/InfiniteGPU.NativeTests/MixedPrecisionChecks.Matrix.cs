using System.Diagnostics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

internal static partial class MixedPrecisionChecks
{
    private static void Benchmark(int rows, int columns)
    {
        if (rows < 1 || columns < 16 || columns % 16 != 0) throw new ArgumentOutOfRangeException(nameof(columns));
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Matrix-");
        try
        {
            var random = new Random(900);
            int packed = checked(rows * (columns / 2));
            string file = Path.Combine(root.FullName, "values");
            string scales = Path.Combine(root.FullName, "scales");
            string global = Path.Combine(root.FullName, "global");
            byte[] data = new byte[packed];
            random.NextBytes(data);
            File.WriteAllBytes(file, data);
            byte[] codes = new byte[packed / 8];
            for (int i = 0; i < codes.Length; i++) codes[i] = (byte)random.Next(32, 127);
            File.WriteAllBytes(scales, codes);
            File.WriteAllBytes(global, BitConverter.GetBytes(0.00005f));
            var index = new BlockMatrixIndex(new WeightSlice[]
            {
                new("projection.weight", file, 0, packed, "U8", [rows, columns / 2]),
                new("projection.weight_scale", scales, 0, packed / 8, "F8_E4M3", [rows, columns / 16]),
                new("projection.weight_scale_2", global, 0, 4, "F32", [1])
            });
            using (var reader = new BlockMatrixReader(index.For("projection.weight")!))
                Measure(reader, "NVFP4", random);
            if (columns % 32 != 0) return;
            data = new byte[checked(rows * columns)];
            random.NextBytes(data);
            for (int i = 0; i < data.Length; i++)
                if ((data[i] & 127) == 127) data[i] = 0;
            codes = new byte[data.Length / 32];
            for (int i = 0; i < codes.Length; i++) codes[i] = (byte)random.Next(109, 116);
            File.WriteAllBytes(file, data);
            File.WriteAllBytes(scales, codes);
            index = new BlockMatrixIndex(new WeightSlice[]
            {
                new("projection.weight", file, 0, data.Length, "F8_E4M3", [rows, columns]),
                new("projection.weight_scale_inv", scales, 0, codes.Length, "U8", [rows, columns / 32])
            });
            using var mx = new BlockMatrixReader(index.For("projection.weight")!);
            Measure(mx, "MXFP8", random);
        }
        finally { root.Delete(true); }
    }

    private static async Task BenchmarkGguf(string path)
    {
        var header = await GgufHeader.ReadAsync(path, 32 << 20, false, default);
        foreach (var group in header.Tensors.Where(t => t.Dimensions.Length == 2 && GgmlVector.Supports(t.Type))
            .GroupBy(t => t.Type))
        {
            // Exercise a short projection and the largest real matrix for this encoding.
            foreach (var t in new[] { group.MinBy(t => t.Length)!, group.MaxBy(t => t.Length)! }.DistinctBy(t => t.Length))
            {
                var physical = new WeightSlice(t.Name, path, t.Offset, t.Length, "U8",
                    [t.Dimensions[0], t.Length / t.Dimensions[0]]);
                using var reader = new GgufMatrixRows(physical, t.Type);
                Measure(reader, t.Type.ToString(), new Random(900));
            }
        }
    }

    private static void Measure<T>(T reader, string label, Random random) where T : IMatrixRows, IMatrixVector
    {
        set_num_threads(1);
        using var guard = inference_mode();
        using var scope = NewDisposeScope();
        int rows = reader.Rows, columns = reader.Columns;
        var input = empty(1, columns, dtype: ScalarType.Float32, device: CPU);
        foreach (ref float x in MemoryMarshal.Cast<byte, float>(input.bytes)) x = random.NextSingle() - 0.5f;
        float[] direct = new float[rows];
        if (!Vector())
        {
            Console.WriteLine("No direct packed CPU kernel on this machine.");
            return;
        }
        float[] reference = new float[rows];
        Tiled();
        double[] denseMs = new double[9], vectorMs = new double[9];
        for (int run = 0; run < denseMs.Length; run++)
        {
            var start = Stopwatch.GetTimestamp();
            if (run % 2 == 0) Vector(); else Tiled();
            double first = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            start = Stopwatch.GetTimestamp();
            if (run % 2 == 0) Tiled(); else Vector();
            double second = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            vectorMs[run] = run % 2 == 0 ? first : second;
            denseMs[run] = run % 2 == 0 ? second : first;
        }
        float error = direct.Zip(reference).Max(t => Math.Abs(t.First - t.Second));
        if (!float.IsFinite(error) || error > 1e-4) throw new InvalidDataException($"Packed matvec differs by {error}.");
        double baseline = denseMs.Order().ElementAt(4), fast = vectorMs.Order().ElementAt(4);
        Console.WriteLine($"{label} {rows}x{columns}, 1 CPU thread, median 9 warm runs: " +
            $"FP32 tiles {baseline:F3}ms, packed {fast:F3}ms, {baseline / fast:F2}x, maximum absolute error {error:G3}.");

        bool Vector() => reader.TryMultiply(MemoryMarshal.Cast<byte, float>(input.bytes), direct, default);
        void Tiled()
        {
            using var lifetime = NewDisposeScope();
            int chunk = Math.Min(rows, Math.Max(1, PipelinePlanner.ConversionBufferBytes / sizeof(float) / columns));
            var tile = empty(chunk, columns, dtype: ScalarType.Float32, device: CPU);
            for (int first = 0; first < rows; first += chunk)
            {
                using var step = NewDisposeScope();
                int take = Math.Min(chunk, rows - first);
                var weight = tile.narrow(0, 0, take);
                reader.ReadRows(first, take, MemoryMarshal.Cast<byte, float>(weight.bytes), default);
                var product = nn.functional.linear(input, weight);
                MemoryMarshal.Cast<byte, float>(product.bytes).CopyTo(reference.AsSpan(first));
            }
        }
    }
}
