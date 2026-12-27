using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Diffusion;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    // DenoisingChecks.VideoAdapterReference.py --experts builds these from the
    // uninterrupted Wan-Video/Wan2.2 PyTorch trajectory in Reference.py.
    private static async Task ExpertPhasesAsync(string reference, CancellationToken ct, bool guided = false)
    {
        long live = Tensor.TotalCount;
        SplitTrajectories();
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-DenoisingPhases-");
        try
        {
            foreach (string scenario in new[] { "high", "low", "mixed" })
            {
                string sample = Path.Combine(reference, scenario);
                using var hub = new HubClient(new RepositoryFixture(
                    new(RepositoryFixture.Repository, RepositoryFixture.Revision, Path.Combine(sample, "adapters")),
                    [new(VideoBasis, VideoRevision, Path.Combine(sample, "library"))]));
                var choice = new PipelineAdapter(VideoSelection, "video.safetensors", "alphaOverRank", .75, 4);
                var pair = await VideoBindingAsync(hub, RepositoryFixture.Repository, RepositoryFixture.Revision,
                    choice, DiffusionArchitecture.Wan, scenario == "low" ? 0 : 1, ct, scenario == "high" ? 0 : 1);
                var legacy = CheckExpertLayout(pair.Worker);
                var oldCatalog = CheckExpertLayout(pair.Catalog);
                await CheckNativeStagesAsync(hub, pair.Catalog, pair.Worker, pair.Replay, sample,
                    root.CreateSubdirectory(scenario), false, ct, guided: guided);
                await CheckNativeStagesAsync(hub, oldCatalog, legacy, pair.Replay, sample,
                    root.CreateSubdirectory(scenario + "-legacy"), false, ct);
                if (Tensor.TotalCount != live) throw new InvalidDataException("A noise phase leaked a tensor.");
            }
        }
        finally { root.Delete(true); }
    }

    private static PipelineBundle CheckExpertLayout(PipelineBundle bundle)
    {
        const string task = "text-to-video";
        var split = bundle.ForTask(task, 32);
        var path = split.Network!.Denoising!;
        int first = path.Denoise, second = path.LastDenoise;
        if (path.ExpertPartitionVersion != DenoisingStack.ExpertVersion || second != first + 1 ||
            split.RequiredRuntime != PipelineBundle.ComponentRuntime ||
            split.ForAssignment(task, 32, path.Blocks).Network!.Blocks != path.Blocks)
            throw new InvalidDataException("The phase descriptor was lost.");
        var old = split.ForAssignment(task, 32, path.Blocks - 1);
        var previous = old.Network!.Denoising!;
        var costs = split.Layout!.Blocks;
        if (old.CacheKey != bundle.CacheKey || old.Bytes != bundle.Bytes || old.Adapter != bundle.Adapter ||
            old.Network.Blocks != path.Blocks - 1 || previous.ExpertPartitionVersion.HasValue ||
            previous.LastDenoise != first || old.Layout!.Blocks[first] != costs[first] + costs[second] ||
            old.ForTask(task, 32).Network!.Blocks != previous.Blocks ||
            old.Layout.Diffusion!.Denoising?.LastDenoise != first ||
            JsonSerializer.Serialize(previous).Contains("ExpertPartitionVersion", StringComparison.Ordinal))
            throw new InvalidDataException("The legacy plan changed its identity or cost.");
        if (bundle.Index is { } tensors)
        {
            var rebuilt = old.Network.Measure(tensors, old.Layout.MetadataBytes);
            if (!rebuilt.Blocks.AsSpan().SequenceEqual(old.Layout.Blocks))
                throw new InvalidDataException("The replayed decoder does not match the checkpoint.");
        }
        Reject(() => split.ForAssignment(task, 32, previous.Blocks - 1));
        Reject(() => old.ForAssignment(task, 32, path.Blocks));
        Reject(() => _ = (path with { ExpertPartitionVersion = 2 }).Blocks);
        var collision = new PipelineFile(DenoisingPlan.Name, DenoisingPlan.Name, 1, null);
        Reject(() => HubClient.StageFiles(split with { Files = [.. split.Files, collision] }, new(first, 1)));
        return old;

        static void Reject(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("An incompatible expert assignment was accepted.");
        }
    }

    private static async Task ExpertCacheAsync(PipelineBundle split, HubClient hub, HubReadPolicy policy, string cache,
        LayerRange range, string directory, CancellationToken ct)
    {
        var old = split.ForAssignment("text-to-video", 32, split.Network!.Blocks - 1);
        long bytes = await TensorCache.StagePipelineAsync(cache, 128 * MiB, old, range, directory,
            token => hub.MaterializeAsync(old, range, policy, directory, token), ct);
        var archive = new SafeTensorArchive(directory);
        if (bytes <= 0 || File.Exists(Path.Combine(directory, DenoisingPlan.Name)) ||
            archive.Tensors.Count != old.Index!.Count(t => old.Network!.Includes(t.Name, range)) ||
            !archive.Tensors.Any(t => t.Name.StartsWith("transformer_2.", StringComparison.Ordinal)))
            throw new InvalidDataException("The single-stage lease reused a phase-specific archive.");
    }

    private static void RejectCheckpoint(PipelineJob job, Dictionary<string, JsonElement> inputs, PipelineStage[] stages,
        int index, string directory, string model, string activation, CancellationToken ct)
    {
        // Only alter the clock descriptor on the copy, keeping the IGPA envelope
        // and the per-tensor dimensions valid to exercise the receiver's check.
        byte[] source = File.ReadAllBytes(activation);
        source[^1] ^= 1;
        File.WriteAllBytes(Path.Combine(directory, "input.activation"), source);
        var parameters = new PipelineParameters(job, inputs, new PipelinePartition(stages, index));
        // Check the corrupted clock itself, independently of any live partner.
        if (stages[index].Guidance != null) parameters = parameters.SerialGuidance();
        try { PipelineRunner.RunModel(directory, model, parameters, job.Limits!, 1, ct); }
        catch (InvalidDataException ex) when (ex.Message == "Mismatched flow checkpoint schedule.") { return; }
        throw new InvalidDataException("The solver accepted an incompatible phase checkpoint.");
    }

    private static void SplitTrajectories()
    {
        using var inference = inference_mode();
        int count = 0;
        foreach (var settings in new[]
        {
            new FlowSettings { NativeFlow = true, FlowShift = 12 },
            new FlowSettings { SolverOrder = 1, FlowShift = 3 },
            new FlowSettings { Scheduler = "FlowMatchEulerDiscreteScheduler", Shift = 2 }
        })
        foreach (int steps in new[] { 1, 2, 5, 17 })
        foreach (double threshold in new[] { 1e-6, .25, .6, .875, .99999 })
        {
            using var scope = NewDisposeScope();
            var solver = new FlowSolver(settings, steps);
            var transition = solver.Split(threshold);
            var initial = tensor(new float[] { -.5f, .1f, 4f }).view(1, 1, 1, 1, 3);
            var ticks = new List<int>();
            var expected = solver.Solve(initial.clone(), Predict);
            int boundary = ticks.TakeWhile(t => t >= threshold * settings.NumTrainTimesteps).Count();
            int[] continuous = ticks.ToArray();
            ticks.Clear();
            if (transition.Iteration != boundary) throw new InvalidDataException("Incorrect noise threshold.");
            var partial = solver.Advance([initial.clone()], 0, boundary, Predict);
            var history = partial.Select(t => t.clone()).ToArray();
            var actual = new FlowSolver(settings, steps).Advance(history, boundary, steps, Predict).Single();
            if (!ticks.SequenceEqual(continuous) || !actual.bytes.SequenceEqual(expected.bytes))
                throw new InvalidDataException("A phase reset the noise history or repeated a step.");
            count++;

            Tensor Predict(Tensor sample, int tick)
            {
                ticks.Add(tick);
                return (sample * .25f + tick * .0007f).cos();
            }
        }
        Console.WriteLine($"PASS {count} bitwise flow trajectories, UniPC 1/2 and Euler, including empty phases.");
    }
}
