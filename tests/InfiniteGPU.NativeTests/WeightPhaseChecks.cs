using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

/// <summary>Exercise the same pinned range reader, phase replacement and LoRA graph as a provider.
/// A local repository handler records the traffic without contacting the public Hub.</summary>
internal static partial class WeightPhaseChecks
{
    private sealed record Witness(PredictedToken[] Tokens, StepReport[] Updates, byte[] Snapshot);
    private static readonly int[][] Inputs = [[1, 2, 3, 5], [6, 2, 4], [10, 4, 3, 12]];

    internal static async Task RunAsync(string path, int tokens, int steps, bool inject, bool repeat, bool trace,
        long? rowBytes, bool traffic, CancellationToken ct)
    {
        set_num_threads(1);
        long baseline = Tensor.TotalCount;
        int updates = Math.Abs(steps);
        using var hub = new HubClient(Snapshot(path));
        var revision = await hub.ResolveAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
        var config = revision.Config;
        var job = new Workload(16, 8, AdapterRank: updates > 0 ? 2 : 0, SourceWeightBytes: config.SourceWeightBytes,
            ReturnToEmbedding: config.Shape.Tied, InferenceOnly: updates == 0)
            { StreamWeights = true, CheckpointActivations = steps > 0 };
        var definition = new StageDefinition(config, job, new(0, config.NumHiddenLayers));
        var regular = await hub.ReadManifestAsync(revision, definition, ct);
        var phased = definition with { Workload = job with { PhaseWeights = true, SliceWeightRows = rowBytes.HasValue } };
        var request = regular with { Stage = phased };
        long full = PipelinePlanner.DiskBytes(config.Shape, job, definition.Layers);
        long minimum = PipelinePlanner.DiskBytes(config.Shape, phased.Workload, definition.Layers);
        long limit = rowBytes is > 0 ? rowBytes.Value : minimum;
        if (rowBytes != null && (!revision.HasNativeRows || limit < minimum ||
            new WeightPhasePlan(phased, limit).Intervals.Length == 0))
            throw new InvalidDataException($"Expected a row interval under the supplied allowance (minimum {minimum}).");
        if (full != regular.Weights.Sum(t => t.Slice.Length) || limit >= full)
            throw new InvalidDataException("This witness should require multiple phases below a full archive.");
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-WeightPhases-");
        try
        {
            string root = temp.CreateSubdirectory("cache").FullName;
            string directory = temp.CreateSubdirectory("worker").FullName;
            var timer = Stopwatch.StartNew();
            Witness prior;
            Witness? first = null;
            using (var cold = new TensorCache(root, full))
            {
                var transfer = await cold.StageHubAsync(hub, regular, definition.PeakBytes, directory, ct);
                if (transfer.DownloadedBytes != full) throw new InvalidDataException("Incorrect reference transfer.");
                var archive = new SafeTensorArchive(directory);
                if (repeat) first = await Execute(definition, archive, false);
                prior = await Execute(definition, archive, false);
            }
            File.Delete(Path.Combine(directory, "model.safetensors"));
            double ordinary = timer.Elapsed.TotalSeconds;
            timer.Restart();
            using var cache = new TensorCache(root, limit);
            var host = await cache.OpenPhasesAsync(hub, request, phased.PeakBytes, directory, ct);
            if (host.Count <= 1) throw new InvalidDataException("Expected a sequence of projection phases.");
            long peak = host.Transfer.AssignedBytes;
            long fixedBytes = peak;
            int moves = 0, previous = -1;
            bool fault = inject;
            List<int>? requests = trace || config.Experts != null || rowBytes != null ? [] : null;
            if (traffic)
            {
                var plan = new WeightPhasePlan(phased, limit);
                Console.WriteLine($"Checkpoint size {PipelinePlanner.CheckpointLayers(config.Shape, phased.Workload, phased.Layers)}");
                for (int i = 0; i < plan.Groups.Length; ++i)
                {
                    var group = plan.Groups[i];
                    Console.WriteLine($"Group {i} {group[0].Name}..{group[^1].Name} " +
                        $"{group.Sum(t => t.StorageBytes(config.SourceWeightBytes))} B.");
                }
            }
            using var source = new PhasedWeights(directory, phased, host.Capacity, (index, token) =>
            {
                if (fault && previous == host.Count - 1 && index < previous)
                {
                    fault = false;
                    throw new IOException("Controlled replacement fault.");
                }
                var before = host.Transfer.AssignedBytes;
                host.LoadAsync(index, token).GetAwaiter().GetResult();
                long bytes = host.Transfer.AssignedBytes - before;
                if (bytes <= 0) throw new InvalidDataException("A redundant phase was requested.");
                previous = index;
                requests?.Add(index);
                moves++;
                if (traffic) Console.Write($"{index} ");
                long retained = new DirectoryInfo(root).EnumerateFiles("*.tensor").Sum(t => t.Length);
                peak = Math.Max(peak, checked(fixedBytes + bytes + retained));
                if (peak > limit) throw new InvalidDataException("The private archives exceed the storage limit.");
            });
            var after = await Execute(phased, source, inject, requests);
            if (traffic) Console.WriteLine();
            if (first != null)
            {
                Console.WriteLine($"Reference 1: {string.Join(' ', first.Updates)}. Reference 2: {string.Join(' ', prior.Updates)}.");
                Console.WriteLine($"Phased: {string.Join(' ', after.Updates)}. Repeat score delta " +
                    $"{first.Tokens.Zip(prior.Tokens, (a, b) => Math.Abs(a.Score - b.Score)).DefaultIfEmpty().Max():E5}, " +
                    $"adapter delta {Difference(first.Snapshot, prior.Snapshot):E5}.");
                // Ordinary CPU executions may differ slightly. Never mix reference values
                // per metric: require exact agreement on a complete independent pass.
                if (first.Tokens.SequenceEqual(after.Tokens) && first.Updates.SequenceEqual(after.Updates) &&
                    first.Snapshot.AsSpan().SequenceEqual(after.Snapshot))
                {
                    Console.WriteLine("Exact match to the first ordinary execution.");
                    prior = first;
                }
            }
            if (fault || host.Transfer.AssignedBytes != host.Transfer.DownloadedBytes + host.Transfer.ReusedBytes)
                throw new InvalidDataException("The phase accounting is incomplete.");
            if (!prior.Tokens.Select(x => x.Id).SequenceEqual(after.Tokens.Select(x => x.Id)) ||
                !prior.Updates.Select(x => x.Examples).SequenceEqual(after.Updates.Select(x => x.Examples)))
                throw new InvalidDataException("Different predictions or labels in the phased execution.");
            double score = prior.Tokens.Zip(after.Tokens, (a, b) => Math.Abs(a.Score - b.Score)).DefaultIfEmpty().Max();
            double loss = prior.Updates.Zip(after.Updates, (a, b) => Math.Abs(a.Loss - b.Loss)).DefaultIfEmpty().Max();
            double norm = prior.Updates.Zip(after.Updates, (a, b) => Math.Abs(a.GradientNorm - b.GradientNorm)).DefaultIfEmpty().Max();
            double weights = Difference(prior.Snapshot, after.Snapshot);
            if (!(score < 1e-4 && loss < 1e-5 && norm < 5e-4 && weights < 2e-5))
                throw new InvalidDataException($"Phased inference or training diverged ({score}, {loss}, {norm}, {weights}).");
            Console.WriteLine($"PASS {Path.GetFileName(path)} {config.NumHiddenLayers} layers, " +
                $"storage {full} -> {peak}/{limit} B, {host.Count} phases, {moves} changes, " +
                $"{host.Transfer.DownloadedBytes} B transferred, {host.Transfer.Requests} HTTP ranges, " +
                $"time incl. staging {ordinary:F3}s -> {timer.Elapsed.TotalSeconds:F3}s. " +
                $"tokens [{string.Join(',', after.Tokens.Select(t => t.Id))}], score delta {score:E2}, " +
                $"{updates} updates, loss delta {loss:E2}, norm delta {norm:E2}, adapter delta {weights:E2}.");
        }
        finally { temp.Delete(true); }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException($"Leaked {Tensor.TotalCount - baseline} tensors.");

        async Task<Witness> Execute(StageDefinition stage, IWeights weights, bool expectFault,
            List<int>? requests = null)
        {
            var decoder = new DecoderStage(stage, weights, stage.PeakBytes, ct: ct);
            await using var pipeline = new DecoderPipeline([decoder]);
            if (expectFault)
            {
                var initial = await pipeline.SnapshotAsync(ct);
                try
                {
                    await pipeline.TrainBatchAsync(Inputs, .01, 1e6, ct);
                    throw new InvalidOperationException("The injected phase failure was lost.");
                }
                catch (IOException error) when (error.Message == "Controlled replacement fault.") { }
                var aborted = await pipeline.SnapshotAsync(ct);
                if (aborted.Version != initial.Version || Difference(initial.Stages.Single(), aborted.Stages.Single()) != 0)
                    throw new InvalidDataException("A failed transfer committed an incomplete update.");
            }
            var reports = new StepReport[updates];
            for (int i = 0; i < updates; i++)
            {
                if (traffic && stage.Workload.PhaseWeights) Console.WriteLine($"\nUpdate {i + 1}");
                reports[i] = await pipeline.TrainBatchAsync(Inputs, .01, 1e6, ct);
            }
            var predicted = new List<PredictedToken>();
            if (traffic && stage.Workload.PhaseWeights) Console.WriteLine("\nPrediction");
            await foreach (var token in pipeline.GenerateAsync([1, 6, 7, 8], tokens, ct: ct)) predicted.Add(token);
            if (requests != null)
            {
                // Begin at the same final projection on each pass. The host sees only group ids.
                int last = config.VocabSize - 1;
                int[][] prompts = [[0, 0, 0, 0], [last, last, last, last],
                    [0, last / 3, (int)(2L * last / 3), last], [10, 4, 3, 12]];
                int[]? sequence = null;
                foreach (var prompt in prompts)
                {
                    requests.Clear();
                    await foreach (var _ in pipeline.GenerateAsync(prompt, 1, ct: ct)) { }
                    sequence ??= requests.ToArray();
                    if (sequence.Length == 0 || !sequence.SequenceEqual(requests))
                        throw new InvalidDataException("A private lookup or routing decision changed the host request sequence.");
                }
                Console.WriteLine($"PASS equal host request sequence for {prompts.Length} distinct prompts, " +
                    $"ids 0..{last}, {requests.Count} changes each.");
            }
            return new(predicted.ToArray(), reports, updates == 0 ? [] : (await pipeline.SnapshotAsync(ct)).Stages.Single());
        }
    }

    private static double Difference(byte[] reference, byte[] actual)
    {
        if (reference.Length != actual.Length) throw new InvalidDataException("Adapter payload lengths disagree.");
        if (reference.Length == 0) return 0;
        int start = checked(8 + (int)BinaryPrimitives.ReadInt64LittleEndian(reference));
        if (!reference.AsSpan(0, start).SequenceEqual(actual.AsSpan(0, start)))
            throw new InvalidDataException("Adapter headers disagree.");
        var a = MemoryMarshal.Cast<byte, float>(reference.AsSpan(start));
        var b = MemoryMarshal.Cast<byte, float>(actual.AsSpan(start));
        double maximum = 0;
        for (int i = 0; i < a.Length; i++) maximum = Math.Max(maximum, Math.Abs(a[i] - b[i]));
        return maximum;
    }
}
