using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

/// <summary>Force wraparound, partially filled rings and multi-row continuations after single-token decoding.</summary>
internal static class RollingAttentionChecks
{
    internal static void Verify()
    {
        set_num_threads(1);
        using var frozen = no_grad();
        long baseline = Tensor.TotalCount;
        int[] chunks = [1, 4, 1, 1, 1, 1, 1, 2, 1, 10, 1, 3, 1, 1, 8, 1, 1, 1, 1, 3, 14, 1];
        foreach (var precision in new[] { ScalarType.Float32, ScalarType.BFloat16 })
        {
            var root = Directory.CreateTempSubdirectory("infinitegpu-history-");
            try
            {
                VerifyMixedPages(root, precision);
                foreach (int pageRows in new[] { 0, 1, 3, 8, 39 })
                foreach (double? cap in new double?[] { null, 0.75 })
                {
                    double maximum = 0;
                    foreach (int window in new[] { 0, 1, 2, 3, 5, 6, 9, 22, chunks.Sum() - 1, chunks.Sum() + 1 })
                    foreach (int heads in new[] { 2, 6 })
                        maximum = Math.Max(maximum, VerifySequence(chunks, window, heads, precision, pageRows, root.FullName, cap));
                    if (!(maximum <= (precision == ScalarType.Float32 ? 3e-6 : .008)) || root.EnumerateFiles().Any())
                        throw new InvalidDataException($"Invalid rolling attention on pages of {pageRows}, error {maximum:E4}.");
                    Console.WriteLine($"PASS {precision} rolling attention, page={pageRows}, cap={cap}, 20 sequences, error {maximum:E4}.");
                }
            }
            finally { root.Delete(true); }
        }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException($"Leaked {Tensor.TotalCount - baseline} tensors.");
    }

    private static void VerifyMixedPages(DirectoryInfo root, ScalarType dtype)
    {
        const int window = 11, context = 83, heads = 4, kv = 2, width = 8;
        const string pattern = "ssffsfsfsffs";
        int[] chunks = [6, 8, 2, 1, 1, 10, 4, 17, 7, 27];
        var shape = new TransformerShape(pattern.Length, heads * width, 96, heads, kv, width, 128, context,
            false, false, 1e4, 1e-6, SlidingWindow: window, WindowPattern: pattern);
        var work = new Workload(context, chunks.Max(), WeightBytes: dtype == ScalarType.Float32 ? 4 : 2)
            { AttentionPageTokens = 7 };
        using var scratch = new AttentionWorkspace(shape, work);
        using var rng = new Generator(7343, CPU);
        using var scope = NewDisposeScope();
        using var sequence = new SequenceState(shape, new(0, pattern.Length), work, root.FullName, scratch);
        var key = randn([pattern.Length, kv, context, width], generator: rng, dtype: dtype);
        var values = randn([pattern.Length, kv, context, width], generator: rng, dtype: dtype);
        var queries = randn([pattern.Length, heads, context, width], generator: rng, dtype: dtype);
        double maximum = 0;
        int offset = 0;
        foreach (int n in chunks)
        {
            for (int layer = pattern.Length - 1; layer >= 0; --layer)
            {
                using var step = NewDisposeScope();
                var pages = sequence.Cache[layer].Pages!;
                Tensor Section(Tensor x) => x.select(0, layer).narrow(1, offset, n);
                Tensor Invoke(CancellationToken ct) => pages.Attend(Section(queries), Section(key),
                    Section(values), shape, offset, n, ct);
                if (offset > 0 && layer == 0)
                {
                    using var stop = new CancellationTokenSource();
                    stop.Cancel();
                    try
                    {
                        Invoke(stop.Token);
                        throw new InvalidDataException("A cancelled history read was accepted.");
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
                var actual = Invoke(default);
                var mask = TorchSharp.torch.full(new long[] { n, offset + n }, float.NegativeInfinity, dtype: ScalarType.Float32)
                    .triu_(offset + 1);
                if (pattern[layer] == 's') mask.add_(full_like(mask, float.NegativeInfinity).tril_(offset - window));
                Tensor Prefix(Tensor x) => x.select(0, layer).narrow(1, 0, offset + n)
                    .unsqueeze(1).expand(-1, heads / kv, -1, -1).to_type(ScalarType.Float32);
                var expected = F.scaled_dot_product_attention(Section(queries).reshape(kv, heads / kv, n, width)
                    .to_type(ScalarType.Float32), Prefix(key), Prefix(values), mask)
                    .reshape(heads, n, width).transpose(0, 1).reshape(n, heads * width).to_type(dtype);
                double error = (expected - actual).abs().max().to_type(ScalarType.Float32).item<float>();
                maximum = Math.Max(maximum, error);
            }
            offset += n;
        }
        if (offset != context || !(maximum <= (dtype == ScalarType.Float32 ? 3e-6 : .008)))
            throw new InvalidDataException($"Invalid interleaved attention pages, error {maximum:E4}.");
        var file = root.EnumerateFiles().Single();
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var reader = File.OpenRead(file.FullName);
                throw new InvalidDataException("Attention history can be read by another handle.");
            }
            catch (IOException) { }
        }
        Console.WriteLine($"PASS {dtype} interleaved full and sliding history, {pattern.Length} layers, error {maximum:E4}.");
    }

    private static double VerifySequence(int[] chunks, int window, int heads, ScalarType dtype, int pageRows, string directory, double? cap)
    {
        using var scope = NewDisposeScope();
        using var rng = new Generator(9745, CPU);
        const int d = 8, kv = 2;
        int context = chunks.Sum(), group = heads / kv;
        var shape = new TransformerShape(1, heads * d, 96, heads, kv, d, 128, context, false, false, 1e4, 1e-6,
            SlidingWindow: window);
        if (cap != null)
            shape = shape with { Residuals = new(false, "gelu", 1, 1, 10000, null, false, cap) };
        Tensor Sample(int n) => randn([context, n, d], generator: rng, dtype: dtype).transpose(0, 1);
        var q = Sample(heads);
        var k = Sample(kv);
        var v = Sample(kv);
        Tensor Expand(Tensor x) => x.unsqueeze(1).expand(-1, group, -1, -1);
        var mask = TorchSharp.torch.full(new long[] { context, context }, float.NegativeInfinity, dtype: dtype).triu_(1);
        if (window > 0) mask.add_(full_like(mask, float.NegativeInfinity).tril_(-window));
        // Compare online FP32 accumulation with unblocked FP32 attention on exactly the
        // same stored samples. Round once at the output boundary, including in BF16.
        var precision = pageRows == 0 ? dtype : ScalarType.Float32;
        var queries = q.view(kv, group, context, d).to_type(precision);
        var keys = Expand(k).to_type(precision);
        var values = Expand(v).to_type(precision);
        var dense = cap is { } bound
            ? ((queries.matmul(keys.transpose(-1, -2)).to_type(ScalarType.Float32) / Math.Sqrt(d) / bound).tanh() * bound
                + mask.to_type(ScalarType.Float32))
                .softmax(-1, ScalarType.Float32).to_type(precision).matmul(values)
            : F.scaled_dot_product_attention(queries, keys, values, mask.to_type(precision));
        var reference = dense.reshape(heads, context, d).transpose(0, 1).reshape(context, heads * d).to_type(dtype);
        var work = new Workload(context, chunks.Max(), WeightBytes: dtype == ScalarType.Float32 ? 4 : 2)
            { AttentionPageTokens = pageRows };
        using var scratch = new AttentionWorkspace(shape, work);
        using var sequence = new SequenceState(shape, new(0, 1), work, directory, scratch);
        var cache = sequence.Cache[0];
        int start = 0;
        double max = 0;
        foreach (int count in chunks)
        {
            using var step = NewDisposeScope();
            int retained = window == 0 ? start : Math.Min(window - 1, start);
            var rotation = new RotaryTable([], q, start, count, window: window, cachedPrefix: retained, paged: pageRows != 0);
            var actual = DecoderBlock.Grouped(q.narrow(1, start, count), k.narrow(1, start, count),
                v.narrow(1, start, count), rotation, shape, cache, start, count, default);
            double diff = (reference.narrow(0, start, count) - actual).abs().max().to_type(ScalarType.Float32).item<float>();
            max = Math.Max(max, diff);
            start += count;
        }
        return max;
    }
}
