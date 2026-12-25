using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

internal static class TokenLossChecks
{
    internal static void Verify()
    {
        set_num_threads(1);
        long baseline = Tensor.TotalCount;
        foreach (var (rows, vocabulary) in new[] { (1, 2), (3, 37), (11, 32768), (8, 248320) })
        foreach (var (weight, gated, precision) in new[]
        {
            (1d, false, ScalarType.Float32), (.3125, false, ScalarType.BFloat16), (1d / 3, true, ScalarType.Float32)
        })
        {
            using var scope = NewDisposeScope();
            using var generator = new Generator(9785, CPU);
            var input = randn([rows, vocabulary], generator: generator).mul_(gated ? 30 : 3).to_type(precision);
            var targets = Targets(rows, vocabulary);
            var first = input.detach().requires_grad_(true);
            var second = input.detach().requires_grad_(true);
            var expected = Reference(Logits(first), targets, weight);
            var actual = TokenLoss.Backward(Logits(second), targets, weight, default);
            double diff = (first.grad! - second.grad!).abs().max().to_type(ScalarType.Float32).item<float>();
            if (!(Math.Abs(actual - expected) < 1e-6 && diff < 1e-6))
                throw new InvalidDataException($"Changed cross entropy. Loss {actual} vs {expected}, gradient Δ={diff:E3}.");
            Console.WriteLine($"PASS {rows}x{vocabulary} {precision} gated={gated} Δloss={actual - expected:E2} Δgrad={diff:E2}.");

            Tensor Logits(Tensor leaf)
            {
                var value = gated ? (leaf * .1).tanh() * 10 : leaf;
                return value.dtype == ScalarType.Float32 ? value : value.to_type(ScalarType.Float32);
            }
        }
        foreach (var (count, width, vocabulary) in new[]
            { (1, 7, 37), (11, 8, 248320), (4, 1024, 4099), (33, 32, 32777), (65, 16, 131077) })
        {
            CheckHead(count, width, vocabulary, null);
            CheckHead(count, width, vocabulary, (4.25, 2.75));
        }
        var fixture = Directory.CreateTempSubdirectory("InfiniteGPU-Head-");
        try
        {
            MixedPrecisionChecks.WriteModel(fixture, quantizeHead: true);
            CheckCheckpoint(fixture.FullName, 13, 1);
        }
        finally { fixture.Delete(true); }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException($"Leaked {Tensor.TotalCount - baseline} tensors.");
    }

    private static void CheckHead(int count, int width, int vocabulary, (double Multiplier, double Cap)? scale)
    {
        using var scope = NewDisposeScope();
        using var rng = new Generator(392, CPU);
        var features = randn([count, width], generator: rng).requires_grad_(true);
        var weights = randn([vocabulary, width], generator: rng).mul_(1 / Math.Sqrt(width));
        using var rows = new RecordingRows(weights);
        int[] labels = Enumerable.Range(0, count).Select(i => (i % 3) switch
            { 0 => vocabulary - 1, 1 => 0, _ => vocabulary / 2 }).ToArray();
        const double weight = .3125;
        var scores = F.linear(features, weights);
        if (scale is { } s) scores = (scores * (s.Multiplier / s.Cap)).tanh() * s.Cap;
        var expected = Reference(scores, tensor(Array.ConvertAll(labels, n => (long)n)), weight);
        var result = TiledHead.LossAndGradient(rows, features, labels, weight, default, scale);
        double error = (features.grad! - result.Gradient).abs().max().item<float>();
        if (!(Math.Abs(result.Loss - expected) < 1e-5 && error < 1e-6 && rows.Visited == vocabulary))
            throw new InvalidDataException($"Invalid tiled head. Loss {result.Loss} vs {expected}, gradient Δ={error:E3}.");
        Console.WriteLine($"PASS head {count}x{width}x{vocabulary} capped={scale.HasValue}, {rows.Reads} reads, " +
            $"Δloss={Math.Abs(result.Loss - expected):E2}, Δgrad={error:E2}.");
    }

    internal static void CheckCheckpoint(string directory, int count, int threads)
    {
        set_num_threads(threads);
        var archive = new SafeTensorArchive(directory);
        var matrix = new BlockMatrixIndex(archive.Tensors).For("lm_head.weight")
            ?? throw new InvalidDataException("A block-scaled vocabulary is required.");
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "config.json")));
        var text = GatedDecoderGeometry.Read(config.RootElement).TextConfig;
        using var rows = new BlockMatrixReader(matrix);
        if (rows.Rows != text.VocabSize || rows.Columns != text.HiddenSize)
            throw new InvalidDataException("Unexpected vocabulary dimensions.");
        using var scope = NewDisposeScope();
        using var generator = new Generator(9785, CPU);
        var inputs = randn([count, rows.Columns], generator: generator);
        int[] labels = Enumerable.Range(0, count).Select(i => (int)((long)(i + 1) * rows.Rows / count - 1)).ToArray();
        var targets = tensor(Array.ConvertAll(labels, n => (long)n));
        var projection = new FrozenMatrix(rows, false, new FrozenMatrix.GradientStep());
        const double weight = .3125;
        using var process = Process.GetCurrentProcess();
        var start = Stopwatch.StartNew();
        var (loss, gradient) = TiledHead.LossAndGradient(rows, inputs, labels, weight, default,
            (text.OutputMultiplier, text.FinalLogitSoftcapping));
        double once = start.Elapsed.TotalMilliseconds;
        process.Refresh();
        long peak = process.PeakPagedMemorySize64;
        start.Restart();
        var leaf = inputs.detach().requires_grad_(true);
        var logits = projection.Project(leaf, null, default, null, null);
        double cap = text.FinalLogitSoftcapping;
        // Match DecoderStage's fallback so the second pass includes the input derivative
        // and reuses the streamed logits rather than retaining a full cross-entropy graph.
        var scaled = logits.mul_(text.OutputMultiplier / cap).tanh_() * cap;
        var expected = TokenLoss.Backward(scaled, targets, weight, default);
        double twice = start.Elapsed.TotalMilliseconds;
        process.Refresh();
        double error = (leaf.grad! - gradient).abs().max().item<float>();
        if (!(Math.Abs(loss - expected) < 1e-5 && error < 1e-6))
            throw new InvalidDataException($"Changed {matrix.Encoding} loss {loss} vs {expected}, gradient Δ={error:E3}.");
        Console.WriteLine($"PASS {matrix.Encoding} rounded={rows.ActivationScale.HasValue}, " +
            $"{count}x{rows.Columns}x{rows.Rows}, {matrix.Bytes} bytes, " +
            $"Δloss={Math.Abs(loss - expected):E2}, Δgrad={error:E2}, " +
            $"single scan {once:F0} ms, two scans {twice:F0} ms, " +
            $"peak {peak >> 20}/{process.PeakPagedMemorySize64 >> 20} MiB.");
    }

    private sealed class RecordingRows(Tensor weights) : IMatrixRows
    {
        public int Rows { get; } = checked((int)weights.size(0));
        public int Columns { get; } = checked((int)weights.size(1));
        public int Visited { get; private set; }
        public int Reads { get; private set; }
        public void ReadRows(int first, int count, Span<float> target, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (first != Visited || count * Columns * sizeof(float) > PipelinePlanner.ConversionBufferBytes)
                throw new InvalidDataException("Repeated or oversized projection read.");
            MemoryMarshal.Cast<byte, float>(weights.bytes).Slice(first * Columns, count * Columns).CopyTo(target);
            Visited += count;
            Reads++;
        }

        public void Dispose() { }
    }

    internal static void Benchmark(bool reuse, int rows, int vocabulary)
    {
        set_num_threads(1);
        using var scope = NewDisposeScope();
        using var generator = new Generator(9785, CPU);
        var input = randn([rows, vocabulary], generator: generator);
        var targets = Targets(rows, vocabulary);
        var process = Process.GetCurrentProcess();
        long initial = process.PrivateMemorySize64;
        double[] durations = new double[11];
        float loss = 0;
        for (int i = -3; i < durations.Length; ++i)
        {
            using var run = NewDisposeScope();
            var logits = input.detach().requires_grad_(true);
            long start = Stopwatch.GetTimestamp();
            loss = reuse ? TokenLoss.Backward(logits, targets, .5, default) : Reference(logits, targets, .5);
            if (i >= 0) durations[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        process.Refresh();
        Console.WriteLine($"{rows}x{vocabulary} reuse={reuse} median={durations.Order().ElementAt(5):F3}ms " +
            $"peak={process.PeakPagedMemorySize64 >> 20}MiB increase={(process.PeakPagedMemorySize64 - initial) >> 20}MiB loss={loss:F6}.");
    }

    private static float Reference(Tensor logits, Tensor targets, double weight)
    {
        var loss = F.cross_entropy(logits, targets);
        if (weight == 1) loss.backward();
        else (loss * weight).backward();
        return loss.item<float>();
    }

    private static Tensor Targets(int rows, int vocabulary) =>
        tensor(Enumerable.Range(0, rows).Select(i => i % 3 == 0 ? 0L : i % 3 == 1 ? vocabulary - 1L : vocabulary / 2L).ToArray());
}
