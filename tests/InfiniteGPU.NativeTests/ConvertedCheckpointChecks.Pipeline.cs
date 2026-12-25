using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;

internal static partial class ConvertedCheckpointChecks
{
    /// <summary>Exercise the production cache/worker boundary offline and export both passes for AppContainer replay.</summary>
    internal static async Task PipelineAsync(string source, string task, string destination, string? image)
    {
        using var trace = new Trace(new RepositoryFixture(source));
        using var hub = new HubClient(trace);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = cancellation.Token;
        const int tokens = 5;
        var catalog = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
        var policy = new HubReadPolicy().ForWorker(RoundTrip(catalog.ForCatalog().CheckpointHeaders()));
        trace.GetRequests();
        var bundle = (await hub.InspectAsync(catalog.Repository, catalog.Revision, ct, policy)).ForTask(task, tokens);
        var network = bundle.Network!;
        Require(trace.GetRequests() == 0 && bundle.Supports(task), "Unsupported stage or extra remote metadata.");
        var plans = PipelinePlanner.PlaceBlocks(bundle.Layout!, 1, long.MaxValue, 2, 2, new long[network.Blocks]);
        var stages = plans.Select(p => new PipelineStage(p.Range.Start, p.Range.Count, p.MemoryBytes, p.DownloadBytes)).ToArray();
        var limits = new PipelineRuntimeLimits();
        var job = new PipelineJob(bundle.Repository, bundle.Revision, task, bundle.Bytes, [], [], tokens,
            PipelineBundle.Runtime, limits);
        var inputs = new Dictionary<string, JsonElement>();
        if (image == null) inputs["text"] = JsonSerializer.SerializeToElement("The weather is fine today.");
        void Prepare(string work)
        {
            if (image != null) File.Copy(image, Path.Combine(work, "input.image"));
        }

        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-FlaxCache-");
        try
        {
            string Local(string name) => temp.CreateSubdirectory(name).FullName;
            string full = Local("full"), baseline = Local("baseline"), cache = Local("cache");
            await hub.MaterializeAsync(bundle, new(0, network.Blocks), policy, full, ct);
            trace.GetRequests();
            Prepare(baseline);
            var expected = PipelineRunner.RunModel(baseline, full, new(job, inputs), limits, 1, ct);
            Require(expected.Ok, expected.Error ?? "Baseline failed.");
            foreach (bool cached in new[] { false, true })
            {
                string mode = cached ? "retained" : "downloaded";
                string Export(string name) => Directory.CreateDirectory(Path.Combine(destination, mode, name)).FullName;
                var chain = new OfflineStageChain(job, inputs, stages, 1, 1, true, Export, Prepare);
                long downloaded = 0;
                for (int i = 0; i < stages.Length; i++)
                {
                    var range = plans[i].Range;
                    var part = Export($"weights-stage-{i}");
                    long bytes = await TensorCache.StagePipelineAsync(cache, 128L << 20, bundle, range, part,
                        token => hub.MaterializeAsync(bundle, range, policy, part, token), ct);
                    downloaded += bytes;
                    var actual = new SafeTensorArchive(part);
                    int requests = trace.Check(bundle.Index!, actual);
                    Require(cached == (bytes == 0) && cached == (requests == 0), "Unexpected transfer on cache replay.");
                    Require(actual.Tensors.All(t => network.Includes(t.Name, range)), "Foreign stage weight.");
                    var result = chain.Run(i, part, true, ct);
                    if (i == stages.Length - 1) CompareResult(expected, result);
                }
                Console.WriteLine($"PASS {task} {mode}={downloaded} B, stages={plans.Length}, " +
                    $"time={chain.Seconds:F3}s, activations={chain.ActivationBytes} B, identical result");
            }
        }
        finally { temp.Delete(true); }
    }

    private static void CompareResult(PipelineReply expected, PipelineReply actual)
    {
        Require(expected.Format == actual.Format && expected.Text == actual.Text &&
            expected.Json?.GetRawText() == actual.Json?.GetRawText(), "Changed result across partitions.");
    }
}
