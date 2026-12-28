using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Testing;
using static TorchSharp.torch;

/// <summary>Local end-to-end decoder comparison. Uses the same pipeline and CPU weights in both paths.</summary>
internal static class DenseRequestProbe
{
    private const int Generated = 2;
    private const string Prompt = "The sky is";
    private sealed record Result(int[] PromptIds, PredictedToken[] Tokens, string Text, DenseTests.Performance Metrics,
        Sample Measured);
    private sealed record Sample(double ElapsedMs, double HeaderMs, double EncodeMs, double LoadMs, double PrefillMs,
        double DecodeMs, double DecodeTextMs, double CpuMs, long AllocatedBytes, double GcPauseMs, int[] Gc,
        long PrivateBytes, long WorkingSetBytes, ProcessIo.Counts? ProcessIo);

    public static async Task RunAsync(string directory, string alternateDigest, int samples)
    {
        if (samples is < 1 or > 1001) throw new ArgumentOutOfRangeException(nameof(samples));
        string alternateAssembly = Path.Combine(AppContext.BaseDirectory, "reference", "InfiniteGPU.Language.dll");
        if (HashFile(alternateAssembly) != alternateDigest) throw new InvalidDataException("Prior assembly mismatch.");
        set_num_threads(1);
        var reference = new AssemblyLoadContext("DenseRequestReference").LoadFromAssemblyPath(Path.GetFullPath(alternateAssembly));
        var selected = typeof(DecoderStage).Assembly;
        if (reference.FullName != selected.FullName || selected.ManifestModule.ModuleVersionId == reference.ManifestModule.ModuleVersionId)
            throw new InvalidDataException("Expected two distinct implementations of the same assembly.");
        var stages = new[] { Constructor(reference), Constructor(selected) };
        using var process = Process.GetCurrentProcess();
        var first = new[] { await Request(directory, stages[0], process), await Request(directory, stages[1], process) };
        double maxDelta = Check(first[0], first[1]);
        var warmups = samples >= 101 ? 8 : 1;
        var elapsed = new[] { new List<Result>(samples), new List<Result>(samples) };
        long live = Tensor.TotalCount;
        int[] gc = new int[GC.MaxGeneration + 1];
        long privateStart = 0;
        for (int i = -warmups; i < samples; i++)
        {
            if (i == 0)
            {
                GC.Collect();
                process.Refresh();
                privateStart = process.PrivateMemorySize64;
                for (int k = 0; k < gc.Length; k++) gc[k] = GC.CollectionCount(k);
            }
            for (int j = 0; j < 2; j++)
            {
                int variant = (i + j) & 1;
                var result = await Request(directory, stages[variant], process);
                maxDelta = Math.Max(maxDelta, Check(first[0], result));
                if (Tensor.TotalCount != live) throw new InvalidDataException("Request retained tensors.");
                if (i >= 0) elapsed[variant].Add(result);
            }
        }
        for (int i = 0; i < gc.Length; i++) gc[i] = GC.CollectionCount(i) - gc[i];
        GC.Collect();
        process.Refresh();
        var summary = new
        {
            samples, warmups, threads = get_num_threads(), concurrency = 1, prompt = Prompt,
            precision = "FP32", weights = "BF16", streamed = true,
            selectedSha256 = HashFile(selected.Location), referenceSha256 = alternateDigest,
            promptTokens = first[0].PromptIds, priorTokens = first[0].Tokens, selectedTokens = first[1].Tokens,
            textSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(first[0].Text))),
            maxScoreDelta = maxDelta, reservedBytes = first[0].Metrics.ReservedBytes, gc, privateStart,
            privateEnd = process.PrivateMemorySize64, peakResidentBytes = process.PeakWorkingSet64,
            prior = Summary(first[0], elapsed[0]), candidate = Summary(first[1], elapsed[1]),
            framework = RuntimeInformation.FrameworkDescription, processor = RuntimeInformation.ProcessArchitecture.ToString(),
            localOnly = true, billedUsd = 0m, networkBytes = 0, energyJoules = (double?)null
        };
        Console.WriteLine(JsonSerializer.Serialize(summary, JsonSerializerOptions.Web));
    }

    private static ConstructorInfo Constructor(Assembly assembly) =>
        assembly.GetType(typeof(DecoderStage).FullName!, throwOnError: true)!.GetConstructors().Single();

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static async Task<Result> Request(string directory, ConstructorInfo constructor, Process process)
    {
        int[] prompt = [];
        PredictedToken[] tokens = [];
        string? text = null;
        DenseTests.Performance performance = default;
        double headerMs = 0, encodeMs = 0, decodeTextMs = 0;
        process.Refresh();
        var cpu = process.TotalProcessorTime;
        var pauses = GC.GetTotalPauseDuration();
        int[] gc = [.. Enumerable.Range(0, GC.MaxGeneration + 1).Select(GC.CollectionCount)];
        var io = ProcessIo.Capture();
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        long started = Stopwatch.GetTimestamp();
        await DenseTests.WithModelAsync(directory, async (config, weights, tokenizer) =>
        {
            headerMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            long stage = Stopwatch.GetTimestamp();
            prompt = tokenizer.Encode(Prompt);
            encodeMs = Stopwatch.GetElapsedTime(stage).TotalMilliseconds;
            if (prompt.Length < 2 || config.SourceWeightBytes != 2 || config.NumHiddenLayers != 30)
                throw new InvalidDataException("Unexpected source checkpoint.");
            var result = await DenseTests.GenerateAsync(config, weights, prompt, Generated, 1, true,
                prompt.Length, report: m => performance = m, create: (definition, source, budget) =>
                    (IDecoderStage)constructor.Invoke([definition, source, budget, null, default(CancellationToken), null, null]));
            tokens = [.. result];
            stage = Stopwatch.GetTimestamp();
            text = tokenizer.Decode(result.Select(t => t.Id));
            decodeTextMs = Stopwatch.GetElapsedTime(stage).TotalMilliseconds;
        });
        double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        var counters = ProcessIo.Since(io);
        for (int i = 0; i < gc.Length; i++) gc[i] = GC.CollectionCount(i) - gc[i];
        var gcPause = GC.GetTotalPauseDuration() - pauses;
        process.Refresh();
        var measured = new Sample(elapsed, headerMs, encodeMs, performance.LoadMs, performance.PrefillMs,
            performance.DecodeMs, decodeTextMs, (process.TotalProcessorTime - cpu).TotalMilliseconds,
            allocated, gcPause.TotalMilliseconds, gc, process.PrivateMemorySize64, process.WorkingSet64, counters);
        return new(prompt, tokens, text ?? throw new InvalidDataException("No decoded text."), performance, measured);
    }

    private static double Check(Result expected, Result actual)
    {
        if (actual.Tokens.Length != Generated || actual.Text.Length == 0 || !actual.PromptIds.SequenceEqual(expected.PromptIds)
            || actual.Text != expected.Text || !actual.Tokens.Select(t => t.Id).SequenceEqual(expected.Tokens.Select(t => t.Id))
            || actual.Metrics.ReservedBytes != expected.Metrics.ReservedBytes || actual.Metrics.ReservedBytes <= 0)
            throw new InvalidDataException("End-to-end decoding changed a token, decoded text or reservation.");
        double error = 0;
        foreach (var (left, right) in expected.Tokens.Zip(actual.Tokens))
        {
            double delta = Math.Abs(left.Score - right.Score);
            if (!double.IsFinite(delta) || delta > Math.Min(.001, 1e-5 + 1e-5 * Math.Abs(left.Score)))
                throw new InvalidDataException($"Changed score by {delta:E6}.");
            error = Math.Max(error, delta);
        }
        return error;
    }

    private static object Summary(Result first, List<Result> samples)
    {
        var times = samples.Select(r => r.Measured.ElapsedMs).Order().ToArray();
        double Rank(int p) => times[(times.Length * p + 99) / 100 - 1];
        double Median(Func<Result, double> metric) => samples.Select(metric).Order().ElementAt(samples.Count / 2);
        return new
        {
            firstMs = first.Measured.ElapsedMs, p50Ms = Rank(50), p95Ms = Rank(95), p99Ms = Rank(99),
            requestsPerSecond = 1000d * samples.Count / times.Sum(), tokensPerSecond = 1000d * samples.Count * Generated / times.Sum(),
            loadMs = Median(r => r.Metrics.LoadMs), prefillMs = Median(r => r.Metrics.PrefillMs),
            decodeMs = Median(r => r.Metrics.DecodeMs), managedBytes = Median(r => r.Measured.AllocatedBytes),
            readBytes = samples.All(r => r.Measured.ProcessIo != null) ? Median(r => r.Measured.ProcessIo!.ReadBytes) : (double?)null,
            observations = samples.Select(r => r.Measured)
        };
    }
}
