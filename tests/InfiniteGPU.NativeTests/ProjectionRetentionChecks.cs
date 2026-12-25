using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

internal static class ProjectionRetentionChecks
{
    internal static async Task Run(string path, int stages, int tokens, int threads, int repeats)
    {
        if (stages < 1 || tokens < 2 || threads < 1 || repeats < 1) throw new ArgumentOutOfRangeException(nameof(tokens));
        set_num_threads(threads);
        if (File.Exists(path))
        {
            var archive = await GgufArchive.OpenAsync(path, 32 << 20, default);
            await Compare(archive.Config, archive);
        }
        else await Compare(DecoderConfig.Read(path), new SafeTensorArchive(path));

        async Task Compare(DecoderConfig config, IWeights weights)
        {
            var model = config.Shape;
            Console.WriteLine($"{model.Layers} layers, width {model.Width}, {model.Experts?.Count ?? 0} experts, " +
                $"{tokens} outputs on {threads} threads.");
            if (stages > model.Layers) throw new InvalidDataException("Too many stages.");
            int[] prompt = [504, 3575, 282, 4649, 314];
            for (int i = 0; i < prompt.Length; i++) prompt[i] %= model.Vocabulary;
            var shape = new Workload(tokens + prompt.Length - 1, prompt.Length,
                SourceWeightBytes: config.SourceWeightBytes, InferenceOnly: true, Frames: tokens,
                ReturnToEmbedding: model.Tied && stages > 1) { StreamWeights = true };
            string all = new('1', model.Layers);
            string alternating = new(Enumerable.Range(0, model.Layers).Select(i => i % 2 == 0 ? '1' : '0').ToArray());
            (string Name, ProjectionRetention? Choice)[] modes =
            [
                ("stream", null), ("partial", new(alternating, false)), ("blocks", new(all, false)),
                ("head", new(new('0', model.Layers), true)), ("both", new(all, true))
            ];
            if (model.Experts is { Stacked: false })
                modes = [.. modes, ("reuse", new(all, true) { ExpertReaders = true })];
            var timings = modes.ToDictionary(m => m.Name, _ => new List<DenseTests.Performance>());
            List<PredictedToken>? reference = null;
            double error = 0;
            for (int pass = 0; pass <= repeats; ++pass)
            {
                foreach (var (name, choice) in pass % 2 == 0 ? modes.AsEnumerable() : modes.Reverse())
                {
                    var job = shape with { ResidentProjections = choice };
                    var result = await DenseTests.GenerateAsync(config, weights, prompt, tokens, stages, true,
                        prompt.Length, job, report => { if (pass > 0) timings[name].Add(report); });
                    reference ??= result;
                    if (result.Count < 2) throw new InvalidDataException("This input stopped before decoding.");
                    if (!result.Select(r => r.Id).SequenceEqual(reference.Select(r => r.Id)))
                        throw new InvalidDataException($"Changed token decisions for {name}.");
                    foreach (var pair in result.Zip(reference))
                        error = Math.Max(error, Math.Abs(pair.First.Score - pair.Second.Score));
                    if (!double.IsFinite(error) || error > .001)
                        throw new InvalidDataException($"Projection error {error:G8} for {name}.");
                }
            }

            foreach (var (name, results) in timings)
            {
                var median = results.OrderBy(r => r.TotalMs).ElementAt(results.Count / 2);
                Console.WriteLine($"{name} load {median.LoadMs:F2}ms, prefill {median.PrefillMs:F2}ms, " +
                    $"decode {median.DecodeMs / (reference!.Count - 1):F2}ms/token, total {median.TotalMs:F2}ms, " +
                    $"budget {median.ReservedBytes / 1048576d:F2} MiB");
            }
            Console.WriteLine($"PASS {repeats} alternating measurements after warmup, {reference!.Count} exact IDs, max score difference {error:G6}.");
        }
    }
}
