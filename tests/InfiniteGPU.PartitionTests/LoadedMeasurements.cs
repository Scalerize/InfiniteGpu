using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Xunit;
using Xunit.Abstractions;

namespace InfiniteGPU.PartitionTests;

internal static class LoadedMeasurements
{
    // The full-batch control and one third of the parallel schedule run in the same
    // process using the same model and session cache. IPC and both wire codecs count.
    internal static async Task BertThroughput(ITestOutputHelper log, byte[] model)
    {
        if (Environment.GetEnvironmentVariable("INFINITEGPU_ONNX_BENCHMARK") != "1") return;
        const int rows = 18, tokens = 128, shards = 3, repeats = 30;
        NamedOnnxValue[] data =
        [
            Graphs.Input("input_ids", Enumerable.Range(1, rows * tokens).Select(i => (long)(i % 1024)).ToArray(), rows, tokens),
            Graphs.Input("attention_mask", Enumerable.Repeat(1L, rows * tokens).ToArray(), rows, tokens),
            Graphs.Input("token_type_ids", new long[rows * tokens], rows, tokens)
        ];
        var stage = Assert.Single(Graphs.Compiler.Compile(model, data, 128 << 20, 1, microBatchCount: shards));
        using var a = new StageProcess(stage.ModelBytes);
        using var b = new StageProcess(stage.ModelBytes);
        using var c = new StageProcess(stage.ModelBytes);
        StageProcess[] workers = [a, b, c];
        var parts = Enumerable.Range(0, shards).Select(i => InferenceTensors.Slice(data, i, shards).ToArray()).ToArray();
        Task<Dictionary<string, NamedOnnxValue>[]> ParallelBatch() =>
            Task.WhenAll(workers.Select((worker, i) => Task.Run(() => worker.Run(parts[i]))));
        var full = a.Run(data)["last_hidden_state"].AsTensor<float>().ToArray();
        var split = (await ParallelBatch()).SelectMany(p => p["last_hidden_state"].AsTensor<float>()).ToArray();
        Assert.Equal(full.Length, split.Length);
        float error = 0;
        for (int i = 0; i < full.Length; i++) error = Math.Max(error, Math.Abs(full[i] - split[i]));
        Assert.InRange(error, 0, 1e-4f);

        var single = new double[repeats];
        var parallel = new double[repeats];
        for (int iteration = -6; iteration < repeats; iteration++)
        {
            for (int alternate = 0; alternate < 2; alternate++)
            {
                bool together = ((alternate + iteration) & 1) == 1;
                var start = Stopwatch.GetTimestamp();
                if (together) await ParallelBatch();
                else a.Run(data);
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (iteration >= 0) (together ? parallel : single)[iteration] = elapsed;
            }
        }
        Array.Sort(single);
        Array.Sort(parallel);
        log.WriteLine($"BATCH BERT {rows}x{tokens} tokens, {repeats} paired iterations, max error {error:G4}");
        log.WriteLine($"BATCH 1 process p50 {single[14]:F3} ms, p95 {single[28]:F3} ms, " +
            $"3 processes p50 {parallel[14]:F3} ms, p95 {parallel[28]:F3} ms, ratio {single[14] / parallel[14]:F2}.");
    }

    internal static void Record(ITestOutputHelper log, string name, byte[] model,
        IReadOnlyList<CompiledOnnxStage> stages, IReadOnlyList<NamedOnnxValue> inputs)
    {
        if (Environment.GetEnvironmentVariable("INFINITEGPU_ONNX_BENCHMARK") != "1") return;
        var parsed = Graphs.Parser.Deserialize(model);
        var graph = new OnnxGraph(parsed, TensorLayout.ReadInputs(inputs), new OnnxWeights(null), default);
        var window = new StageWindow(graph);
        long naive = 0, naivePeak = 0;
        var allowed = Enumerable.Range(0, graph.CanCut.Length).Where(i => graph.CanCut[i]).ToArray();
        int last = 0;
        for (int i = 1; i <= stages.Count; i++)
        {
            int target = i * graph.Nodes.Length / stages.Count;
            int end = allowed.Where(j => j > last).MinBy(j => Math.Abs(target - j));
            window.Measure(last, end);
            naive += window.TransferBytes;
            naivePeak = Math.Max(naivePeak, window.Required);
            last = end;
        }

        using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
        using var original = new InferenceSession(model, options);
        var workers = new List<InferenceSession>();
        try
        {
            foreach (var stage in stages) workers.Add(new InferenceSession(stage.ModelBytes, options));
            var source = inputs.ToDictionary(v => v.Name);
            long uploaded = 0, downloaded = 0;
            int files = 0, imports = 0;
            string full = Time(() =>
            {
                using var pins = new PinnedInferenceInputs(inputs);
                using var results = original.Run(pins.Names, pins.Values);
                foreach (var item in results) InferenceTensors.Copy(item, int.MaxValue);
            });
            string split = Time(() =>
            {
                var filesByName = new Dictionary<string, (byte[] Data, string Digest)>(StringComparer.Ordinal);
                uploaded = downloaded = files = imports = 0;
                foreach (var stage in stages)
                {
                    var feeds = new NamedOnnxValue[stage.InputNames.Count];
                    for (int i = 0; i < stage.InputNames.Count; i++)
                    {
                        var input = stage.InputNames[i];
                        if (source.TryGetValue(input, out var value)) feeds[i] = value;
                        else
                        {
                            var packet = filesByName[input];
                            TensorCodec.Verify(packet.Data, packet.Digest);
                            feeds[i] = TensorCodec.DecodeOwned(input, packet.Data);
                            downloaded += packet.Data.Length;
                            imports++;
                        }
                    }
                    using var pins = new PinnedInferenceInputs(feeds);
                    using var results = workers[stage.Index].Run(pins.Names, pins.Values);
                    foreach (var value in results)
                    {
                        var result = InferenceTensors.Copy(value, int.MaxValue);
                        if (stage.IsTerminal) continue;
                        var bytes = TensorCodec.Encode(result.Data!, result.Dimensions!, int.MaxValue);
                        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                        filesByName.Add(result.Name, (bytes, hash));
                        uploaded += bytes.Length;
                        files++;
                    }
                }
            });
            string fingerprint = Time(() => SHA256.HashData(model));
            log.WriteLine($"MEASURE {name}, full={full}, serial with IGT={split}, model SHA={fingerprint}");
            log.WriteLine($"TRAFFIC {name}, model={model.Length}, staged models={stages.Sum(s => (long)s.ModelBytes.Length)}, " +
                $"activation raw={stages.Sum(s => s.TransferBytes)}, puts={files} ({uploaded}), gets={imports} ({downloaded}), " +
                $"equal node cuts raw={naive} peak={naivePeak}, selected peak={stages.Max(s => s.EstimatedMemoryBytes)}");
        }
        finally { foreach (var worker in workers) worker.Dispose(); }
    }

    private static string Time(Action run)
    {
        for (int i = 0; i < 6; i++) run();
        const int iterations = 40;
        var times = new double[iterations];
        long startBytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            long start = Stopwatch.GetTimestamp();
            run();
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - startBytes;
        Array.Sort(times);
        return $"p50 {times[19]:F3} ms, p95 {times[37]:F3} ms, {bytes / iterations} B/op";
    }
}
