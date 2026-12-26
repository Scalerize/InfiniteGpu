using System.Diagnostics;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

internal static partial class WeightPhaseChecks
{
    internal static async Task DeltaAsync(string? export, CancellationToken ct)
    {
        if (export != null && Path.Exists(export)) throw new ArgumentException("Expected a fresh export path.");
        set_num_threads(1);
        long baseline = Tensor.TotalCount, bytes = CpuStorage.LiveBytes;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-DeltaPhases-");
        try
        {
            var model = export == null ? root.CreateSubdirectory("snapshot") : Directory.CreateDirectory(export);
            DeltaPhaseFixture.Write(model);
            using var hub = new HubClient(new RepositoryFixture(model.FullName));
            var bundle = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
                RepositoryFixture.Revision, ct), new(), ct);
            var revision = bundle.ForTask("text-generation", 1).Decoder ?? throw new InvalidDataException("Missing decoder.");
            var shape = revision.Config.Shape;
            if (bundle.Network?.GridPrompt == null || !revision.CompatibleTokenizer || !revision.HasNativeRows ||
                revision.Config.SourceWeightBytes != 2 || shape.Experts is not { Stacked: true, Selected: 8 } ||
                shape.Delta is not { Pattern: "rrri", Streams: { Count: 4, Lexical.Parts: 8 } })
                throw new InvalidDataException("Expected the complete grid, routed and lexical configuration.");
            string input = root.CreateSubdirectory("input").FullName;
            await File.WriteAllBytesAsync(Path.Combine(input, "tokenizer.json"), await hub.TokenizerAsync(revision, ct), ct);
            using var tokenizer = new DecoderTokenizer(input);
            int[] prompt = tokenizer.Encode("1 + 1 =");
            if (!prompt.AsSpan().SequenceEqual([1, 2, 1, 3])) throw new InvalidDataException("Unexpected tokenization.");
            var archive = new SafeTensorArchive(model.FullName);
            var all = new LayerRange(0, shape.Layers);
            var options = new PlacementOptions(EstimatedInputTokens: prompt.Length)
                { AllowTensorSlices = true, AllowWeightPhases = true, AllowWeightRows = true };
            foreach (int count in new[] { 1, 5 })
            {
                var regular = new Workload(16, 8, WeightBytes: 2, Frames: count, SourceWeightBytes: 2)
                    .WithTokenizer(revision.VocabularyBytes, 16);
                var definition = new StageDefinition(revision.Config, regular, all);
                var expected = await Generate(definition, archive, prompt);
                var streaming = regular with { StreamWeights = true };
                var streamed = await Generate(definition with { Workload = streaming }, archive, prompt);
                CompareTokens(expected, streamed);
                long full = PipelinePlanner.StoredBytes(shape, regular, all);
                var grouped = streaming with { PhaseWeights = true };
                var rows = grouped with { SliceWeightRows = true };
                long memory = PipelinePlanner.EstimateBytes(shape, rows, all);
                if (memory >= definition.PeakBytes) throw new InvalidDataException("Resident reference still fits.");
                await VerifyAsync(WeightPhasePlan.Measure(shape, grouped, all).MinimumBytes, false);
                await VerifyAsync(512L << 10, true);

                async Task VerifyAsync(long available, bool sliced)
                {
                    var worker = new WorkerOffer("pc", memory, 8e9, 125e6, .005, false,
                        CacheLimitBytes: available + regular.LeaderTokenizerFileBytes) { SupportsTensorSlices = true };
                    var fit = PipelinePlanner.Fit(shape, regular, [worker], 0, options, true, ct);
                    if (fit.Placement?.Stages is not [var stage] || stage.Layers != all || stage.PeakBytes > memory ||
                        fit.Workload is not { StreamWeights: true, PhaseWeights: true, WeightBytes: 2 } ||
                        fit.Workload.SliceWeightRows != sliced)
                        throw new InvalidDataException($"No single-PC fit with {memory} B RAM and {available} B storage.");
                    var phased = definition with { Workload = fit.Workload };
                    var manifest = await hub.ReadManifestAsync(revision, phased, ct);
                    if (manifest.Weights.Sum(t => t.Slice.Length) != full ||
                        manifest.Weights.Any(t => t.Slice.Name.StartsWith("model.visual.", StringComparison.Ordinal)))
                        throw new InvalidDataException("Visual weights leaked into the text-only lease.");
                    var plan = new WeightPhasePlan(phased, available);
                    if (sliced && (!plan.Intervals.Any(i => PerLayerEmbedding.IsTable(i.Tensor.Name)) ||
                        !plan.Intervals.Any(i => i.Tensor.Name.Contains(".experts.", StringComparison.Ordinal))))
                        throw new InvalidDataException("The phase test must split both lexical tables and expert banks.");
                    var work = root.CreateSubdirectory($"{count}-{sliced}");
                    var folder = work.CreateSubdirectory("worker").FullName;
                    var storage = work.CreateSubdirectory("cache");
                    using var cache = new TensorCache(storage.FullName, available);
                    var timer = Stopwatch.StartNew();
                    var host = await cache.OpenPhasesAsync(hub, manifest, memory, folder, ct);
                    long permanent = host.Transfer.AssignedBytes, peak = permanent;
                    var reads = PipelinePlanner.ColdReads(shape, phased.Workload, all, worker.CacheLimitBytes);
                    if (reads.PreparationBytes != permanent + regular.LeaderTokenizerFileBytes ||
                        reads.PassBytes != full - permanent)
                        throw new InvalidDataException("The predicted transfer budget differs from the private archive.");
                    var trace = new List<int>();
                    using var source = new PhasedWeights(folder, phased, host.Capacity, (part, token) =>
                    {
                        trace.Add(part);
                        long prior = host.Transfer.AssignedBytes;
                        host.LoadAsync(part, token).GetAwaiter().GetResult();
                        long live = permanent + (host.Transfer.AssignedBytes - prior) +
                            storage.EnumerateFiles("*.tensor").Sum(f => f.Length);
                        peak = Math.Max(peak, live);
                        if (peak > available) throw new InvalidDataException("Delta phase exceeded its storage budget.");
                    });
                    var actual = await Generate(phased, source, prompt);
                    if (!streamed.SequenceEqual(actual))
                        throw new InvalidDataException("A phase replacement changed a token or its score.");
                    // This checkpoint has one prefill chunk, a distinct head and no tied
                    // rows. A complete forward visits every deferred archive exactly once.
                    long expectedBytes = checked(permanent + count * (full - permanent));
                    if (host.Count == 0 || trace.Count != host.Count * count ||
                        trace.Chunk(host.Count).Any(pass => pass.Distinct().Count() != host.Count) ||
                        host.Transfer.AssignedBytes != expectedBytes ||
                        host.Transfer.DownloadedBytes + host.Transfer.ReusedBytes != expectedBytes)
                        throw new InvalidDataException("A deferred projection was skipped or fetched more than once.");
                    Console.WriteLine($"PASS delta streams + PLE + MoE, rows={sliced}, prompt 1 + 1 =, " +
                        $"ids [{string.Join(',', actual.Select(t => t.Id))}], RAM {stage.PeakBytes}/{definition.PeakBytes} B, " +
                        $"disk {peak}/{available} B vs {full}, {trace.Count} switches for {host.Count} phases, " +
                        $"{host.Transfer.DownloadedBytes} B, {host.Transfer.Requests} HTTP ranges, {timer.Elapsed.TotalSeconds:F2}s.");
                    if (count != 1) return;
                    int[] first = [.. trace];
                    trace.Clear();
                    await Generate(phased, source, [0, 100, 511, shape.Vocabulary - 1]);
                    if (!trace.SequenceEqual(first))
                        throw new InvalidDataException("A private lookup changed the weight phase sequence.");
                }
            }
        }
        finally { root.Delete(true); }
        if (Tensor.TotalCount != baseline || CpuStorage.LiveBytes != bytes)
            throw new InvalidDataException("Delta phases leaked native weights or tensors.");

        async Task<PredictedToken[]> Generate(StageDefinition stage, IWeights weights, int[] ids)
        {
            var decoder = new DecoderStage(stage, weights, stage.PeakBytes, ct: ct);
            await using var pipeline = new DecoderPipeline([decoder]);
            var tokens = new List<PredictedToken>();
            await foreach (var token in pipeline.GenerateAsync(ids, stage.Workload.Frames, ct: ct)) tokens.Add(token);
            if (tokens.Count != stage.Workload.Frames) throw new InvalidDataException("Incomplete prediction.");
            return [.. tokens];
        }

        static void CompareTokens(PredictedToken[] expected, PredictedToken[] actual)
        {
            if (!expected.Select(x => x.Id).SequenceEqual(actual.Select(x => x.Id)) ||
                !expected.Zip(actual).All(p => Math.Abs(p.First.Score - p.Second.Score) <= .03f))
                throw new InvalidDataException("A streamed lexical or expert projection changed the predicted tokens.");
        }
    }
}
