using System.Diagnostics;
using System.Runtime.Intrinsics;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

internal static partial class GgmlBench
{
    internal static void CompareReads(int rows, int columns, int steps)
    {
        if (rows < 1 || columns < 32 || columns % 32 != 0 || steps <= 0)
            throw new ArgumentException("Expected positive rows and steps, and columns divisible by 32.");
        foreach (var type in new[] { GgmlType.Q4_0, GgmlType.Q2_K, GgmlType.Q4_K })
        {
            if (!GgmlTableLayout.Supports(type) || columns % GgmlBlock.For(type).Elements != 0) continue;
            string file = Path.GetTempFileName();
            try { CompareReads(type, file, rows, columns, steps); }
            finally { File.Delete(file); }
        }
    }

    private static void CompareReads(GgmlType type, string file, int rows, int columns, int steps)
    {
        var random = new Random(276);
        var block = GgmlBlock.For(type);
        int stride = checked((int)block.RowBytes(columns));
        var packed = new byte[checked(stride * rows)];
        random.NextBytes(packed);
        for (int i = 0; i < packed.Length; i += block.Bytes)
            Initialize(type, packed.AsSpan(i, block.Bytes), random);
        File.WriteAllBytes(file, packed);

        const int budget = PipelinePlanner.ConversionBufferBytes;
        var shared = new GgmlProjectionWorkspace(budget, steps, 1e-5);
        var slice = new WeightSlice("test", file, 0, packed.Length, "U8", [rows, stride]);
        using var direct = new GgufMatrixRows(slice, type);
        using var adaptive = new GgufMatrixRows(slice, type, shared);
        var input = new float[columns];
        var expected = new float[rows];
        var actual = new float[rows];
        // The direct kernel runs on both paths. Only preparation specific to the candidate
        // belongs in the comparison, and all construction, profiling and lookups are timed.
        Project(direct, expected);
        double directMs = 0, adaptiveMs = 0, setupMs = 0, maxError = 0;
        for (int i = 0; i < steps; i++)
        {
            for (int j = 0; j < input.Length; ++j) input[j] = random.NextSingle() - .5f;
            for (int k = 0; k < 2; k++)
            {
                if (k == i % 2)
                    directMs += Project(direct, expected);
                else
                {
                    double elapsed = Project(adaptive, actual);
                    if (i + 1 == GgmlProjectionWorkspace.WarmCalls) setupMs = elapsed;
                    adaptiveMs += elapsed;
                }
            }
            maxError = Math.Max(maxError, Relative(actual, expected));
        }
        if (shared.UsedBytes > budget) throw new InvalidOperationException("Tile budget exceeded.");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            type = type.ToString(), rows, columns, steps, wide = Vector512.IsHardwareAccelerated,
            prepared = adaptive.PreparedRows, bytes = shared.UsedBytes, maxError, setupMs, directMs, adaptiveMs
        }));

        double Project(GgufMatrixRows matrix, float[] result)
        {
            long start = Stopwatch.GetTimestamp();
            if (!matrix.TryMultiply(input, result, default)) throw new NotSupportedException(type.ToString());
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
    }
}
