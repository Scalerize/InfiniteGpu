using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Testing;
using static TorchSharp.torch;

internal static partial class MixedPrecisionChecks
{
    // Compare the same physical BF16 rows, tile heights, FP32 inputs, bias and TorchSharp
    // output tensors. A direct call to the unfused path keeps its original BLAS writeback.
    private static void CompareDenseVector(string path, int repeats)
    {
        if (repeats is < 5 or > 10001) throw new ArgumentOutOfRangeException(nameof(repeats));
        set_num_threads(1);
        long alive = Tensor.TotalCount;
        var archive = new SafeTensorArchive(path);
        var matrices = archive.Tensors.Where(s => s.DType == "BF16" &&
                s.Dimensions is [>= 128 and <= 65536, >= 128 and <= 4096] &&
                s.Name.EndsWith(".weight", StringComparison.Ordinal))
            .OrderBy(t => t.Name, StringComparer.Ordinal).DistinctBy(t => (t.Dimensions[0], t.Dimensions[1]))
            .Take(8).ToArray();
        if (matrices.Length == 0) throw new InvalidDataException("A streamed BF16 matrix is required.");
        foreach (var matrix in matrices)
        {
            using var source = new DenseMatrixRows(matrix);
            CheckDenseAutograd(source);
            Compare(source, false, repeats);
            if (source.Rows <= 4096) Compare(source, true, repeats);
            if (Tensor.TotalCount != alive) throw new InvalidDataException("A dense projection retained tensors.");
        }
        // Force non-aligned tails over actual BF16 values without creating a test file.
        var full = matrices.FirstOrDefault(m => m.Length >= 131 * 137 * 2);
        if (full != null)
        {
            using var odd = new DenseMatrixRows(full with { Dimensions = [131, 137], Length = 131 * 137 * 2 });
            CheckDenseAutograd(odd);
            if (Tensor.TotalCount != alive) throw new InvalidDataException("A tail projection retained tensors.");
        }
    }

    private static void CheckDenseAutograd(DenseMatrixRows source)
    {
        if (source.Rows > 4096) return;
        using var scope = NewDisposeScope();
        using var rng = new Generator(4871, CPU);
        var x = randn([1, source.Columns], generator: rng).requires_grad_(true);
        var bias = randn([source.Rows], generator: rng);
        var g = randn([1, source.Rows], generator: rng);
        var step = new FrozenMatrix.GradientStep();
        var matrix = new FrozenMatrix(source, false, step);
        if (DenseVector.TryProject(source, x, bias, false, default, out _))
            throw new InvalidDataException("A direct projection bypassed autograd.");
        var y = matrix.Project(x, bias, default, null, null);
        y.backward([g]);
        step.Check();
        using var guard = no_grad();
        var yRef = TiledLinear.Project(source, x, bias, default);
        var xRef = FrozenMatrix.ProjectTransposed(source, g, null, default);
        var gradient = x.grad ?? throw new InvalidDataException("A streamed projection lost its input gradient.");
        var error = GgmlBench.Relative(Values(y), Values(yRef));
        var dx = GgmlBench.Relative(Values(gradient), Values(xRef));
        if (Vector.IsHardwareAccelerated &&
            (!DenseVector.TryProject(source, x, bias, false, default, out var direct) ||
             !DenseVector.TryProject(source, g, null, true, default, out var adjoint) ||
             !direct.bytes.SequenceEqual(y.bytes) || !adjoint.bytes.SequenceEqual(gradient.bytes)))
            throw new InvalidDataException("The selected projection differed from the autograd result.");
        var strided = empty(source.Columns, 2, dtype: ScalarType.Float32).transpose(0, 1).narrow(0, 0, 1);
        if (DenseVector.TryProject(new MatrixOnly(source), x, null, false, default, out _) ||
            DenseVector.TryProject(source, strided, null, false, default, out _) ||
            DenseVector.TryProject(source, x.expand(2, x.size(1)), null, false, default, out _) ||
            DenseVector.TryProject(source, x.to_type(ScalarType.Float64), null, false, default, out _))
            throw new InvalidDataException("The vector path accepted an incompatible tensor.");
        bool cancelled = false;
        try { using var ignored = matrix.Project(x, bias, new CancellationToken(true), null, null); }
        catch (OperationCanceledException) { cancelled = true; }
        if (!cancelled) throw new InvalidDataException("A cancelled projection read a weight tile.");
        Console.WriteLine($"PASS dense projection and autograd {source.Rows}x{source.Columns} L2={error:E2}, dX={dx:E2}");

        static float[] Values(Tensor value) => MemoryMarshal.Cast<byte, float>(value.contiguous().bytes).ToArray();
    }

    private static void Compare(DenseMatrixRows source, bool adjoint, int repeats)
    {
        using var scope = NewDisposeScope();
        using var rng = new Generator(7194, CPU);
        int width = source.Columns, count = source.Rows;
        var x = randn([1, width], generator: rng);
        var upstream = randn([1, count], generator: rng);
        var bias = randn([count], generator: rng);
        var input = adjoint ? upstream : x;
        var intercept = adjoint ? null : bias;
        var original = input.clone();
        int tile = DenseVector.TileRows(count, width);
        using var mode = no_grad();
        long start = Stopwatch.GetTimestamp();
        bool candidate = DenseVector.TryProject(source, input, intercept, adjoint, default, out var optimized);
        double fusedFirstUs = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        if (candidate != Vector.IsHardwareAccelerated)
            throw new InvalidDataException("The vector path did not follow runtime capabilities.");
        start = Stopwatch.GetTimestamp();
        var firstPrior = Prior();
        double priorFirstUs = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        var oracle = Reference(source, x, upstream, bias, tile, adjoint);
        var unfused = Values(firstPrior);
        var baseline = GgmlBench.Relative(unfused, oracle);
        var selected = Values(optimized ?? Prior());
        var error = GgmlBench.Relative(selected, oracle);
        var difference = GgmlBench.Relative(selected, unfused);
        float maxAbsoluteError = 0;
        double maxToleranceRatio = 0;
        for (int i = 0; i < selected.Length; i++)
        {
            float delta = Math.Abs(selected[i] - oracle[i]);
            maxAbsoluteError = Math.Max(maxAbsoluteError, delta);
            maxToleranceRatio = Math.Max(maxToleranceRatio, delta / (1e-5 + 1e-5 * Math.Abs(oracle[i])));
        }
        if (candidate && !(maxToleranceRatio <= 1))
            throw new ArithmeticException($"Dense {count}x{width}, adjoint={adjoint}, FP32 error ratio {maxToleranceRatio}.");
        if (!original.bytes.SequenceEqual(input.bytes)) throw new ArithmeticException("The input changed.");
        if (!candidate)
        {
            Console.WriteLine($"PASS dense projection fallback {count}x{width} adjoint={adjoint}");
            return;
        }

        int warmups = repeats >= 101 ? 8 : 2;
        int calls = repeats >= 101 ? 1 : Math.Clamp(4_000_000 / checked(width * count), 1, 16);
        using var process = Process.GetCurrentProcess();
        ProcessIo? io = null;
        long privateStart = 0;
        int[] gc = new int[GC.MaxGeneration + 1];
        var times = GgmlBench.SampleMilliseconds([() => Repeat(Prior), () => Repeat(Fused)], repeats, warmups, () =>
        {
            process.Refresh();
            privateStart = process.PrivateMemorySize64;
            for (int i = 0; i < gc.Length; i++) gc[i] = GC.CollectionCount(i);
            io = ProcessIo.Capture();
        });
        var processIo = ProcessIo.Since(io);
        for (int i = 0; i < gc.Length; i++) gc[i] = GC.CollectionCount(i) - gc[i];
        process.Refresh();
        long privateEnd = process.PrivateMemorySize64;
        var prior = Summarize(times[0], calls);
        var fused = Summarize(times[1], calls);
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        Repeat(Prior);
        var priorManaged = (GC.GetAllocatedBytesForCurrentThread() - bytes) / calls;
        bytes = GC.GetAllocatedBytesForCurrentThread();
        Repeat(Fused);
        var managed = (GC.GetAllocatedBytesForCurrentThread() - bytes) / calls;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            rows = count, width, adjoint, lanes = Vector<float>.Count, repeats, calls, warmups,
            priorUs = prior.P50, fusedUs = fused.P50, speedup = prior.P50 / fused.P50,
            priorFirstUs, fusedFirstUs, prior, fused, processIo, gc, privateStart, privateEnd,
            peakResidentBytes = process.PeakWorkingSet64, maxToleranceRatio,
            inputSha256 = Digest(Values(input)), biasSha256 = intercept is null ? null : Digest(Values(intercept)),
            referenceSha256 = Digest(oracle), priorSha256 = Digest(unfused), fusedSha256 = Digest(selected),
            referenceError = baseline, fusedError = error, relativeChange = difference, maxAbsoluteError, priorManaged, managed,
            bf16ReadBytes = 2L * count * width, reads = 1 + (count - 1) / tile,
            priorTileBytes = 4L * tile * width, fusedTileBytes = 2L * tile * width
        }));

        Tensor Prior() => adjoint ? FrozenMatrix.ProjectTransposed(source, input, null, default)
            : TiledLinear.Project(source, input, intercept, default);

        Tensor Fused() => DenseVector.TryProject(source, input, intercept, adjoint, default, out var output)
            ? output : throw new InvalidDataException("Unexpected fallback during timing.");

        void Repeat(Func<Tensor> apply)
        {
            for (int i = 0; i < calls; i++)
            {
                using var output = apply();
            }
        }

        static float[] Values(Tensor value) => MemoryMarshal.Cast<byte, float>(value.bytes).ToArray();
        static string Digest(float[] values) => Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(values.AsSpan())));
    }

    private sealed record LatencyUs(double P50, double P95, double P99, double CallsPerSecond);

    private static LatencyUs Summarize(double[] samples, int calls)
    {
        Array.Sort(samples);
        double Rank(int percent) => samples[(samples.Length * percent + 99) / 100 - 1] * 1000 / calls;
        return new(Rank(50), Rank(95), Rank(99), 1000d * calls * samples.Length / samples.Sum());
    }

    private static float[] Reference(DenseMatrixRows matrix, Tensor input, Tensor gradient, Tensor bias,
        int tile, bool adjoint)
    {
        int width = matrix.Columns, count = matrix.Rows;
        var x = MemoryMarshal.Cast<byte, float>(input.bytes);
        var g = MemoryMarshal.Cast<byte, float>(gradient.bytes);
        var b = MemoryMarshal.Cast<byte, float>(bias.bytes);
        var values = new double[adjoint ? width : count];
        var storage = new ushort[checked(tile * width)];
        for (int first = 0; first < count;)
        {
            int take = Math.Min(tile, count - first);
            matrix.ReadBFloat16Rows(first, take, storage.AsSpan(0, take * width), default);
            for (int i = 0; i < take; i++)
            {
                int row = first + i;
                if (!adjoint) values[row] = b[row];
                for (int j = 0; j < width; j++)
                {
                    double w = BitConverter.Int32BitsToSingle(storage[i * width + j] << 16);
                    if (adjoint) values[j] += w * g[row];
                    else values[row] += w * x[j];
                }
            }
            first += take;
        }
        return Array.ConvertAll(values, value => (float)value);
    }
}
