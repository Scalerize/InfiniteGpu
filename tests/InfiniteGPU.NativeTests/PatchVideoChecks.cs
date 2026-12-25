using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static partial class PatchVideoChecks
{
    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        if (args is ["compare", var reference, var result])
        {
            await CompareFeaturesAsync(reference, result, ct);
            return;
        }
        if (args is ["replay-grid", .. var replay])
        {
            ReplayVideoLayer(replay, ct);
            return;
        }
        if (args is ["retile", var export, var tile, var cores])
        {
            await RetileAsync(export, int.Parse(tile), int.Parse(cores), ct);
            return;
        }
        if (args is ["heads", var directory, var stage, var threads, var pairs])
        {
            CompareHeadBatches(directory, int.Parse(stage), int.Parse(threads), int.Parse(pairs), ct);
            return;
        }
        if (args is ["bounded", .. var bounded])
        {
            await TransferAudit.VerifyVideoAsync(bounded, ct);
            return;
        }
        if (args is ["layer", .. var probe])
        {
            ProbeLayer(probe, ct);
            return;
        }
        if (args is ["queries", var snapshotForQueries])
        {
            Queries(snapshotForQueries, ct);
            return;
        }
        set_num_threads(1);
        long baseline = Tensor.TotalCount;
        var work = Directory.CreateTempSubdirectory("InfiniteGPU-PatchVideo-");
        try
        {
            var input = VideoFixture.Bytes();
            if (args is [var snapshot, "--export", var destination])
            {
                if (Directory.Exists(destination)) throw new ArgumentException("Expected a fresh export path.");
                await VerifyAsync(Directory.CreateDirectory(destination), snapshot, input, ct, true);
            }
            else if (args.Length == 0)
            {
                foreach (var mode in Enum.GetValues<PatchVideoAttention>())
                {
                    var path = work.CreateSubdirectory(mode.ToString());
                    var model = path.CreateSubdirectory("repository");
                    new ImageClassificationFixture().PatchVideo(model.FullName, mode);
                    await VerifyAsync(path, model.FullName, input, ct);
                }
                foreach (int? pool in new int?[] { null, 0, 2 })
                {
                    var path = work.CreateSubdirectory("grid-" + (pool?.ToString() ?? "features"));
                    var model = path.CreateSubdirectory("repository");
                    new ImageClassificationFixture().RotatedVideo(model.FullName, pool);
                    await VerifyAsync(path, model.FullName, input, ct);
                }
                var grouped = work.CreateSubdirectory("grouped");
                var large = grouped.CreateSubdirectory("repository");
                new ImageClassificationFixture().RotatedVideo(large.FullName, null, heads: 5, imageSize: 36);
                await VerifyAsync(grouped, large.FullName, input, ct);
                var features = work.CreateSubdirectory("spatial-features");
                var repository = features.CreateSubdirectory("repository");
                new ImageClassificationFixture().PatchVideo(repository.FullName, PatchVideoAttention.Spatial, classifier: false);
                await VerifyAsync(features, repository.FullName, input, ct);
                foreach (bool mean in new[] { false, true })
                {
                    var path = work.CreateSubdirectory(mean ? "mean" : "first");
                    var model = path.CreateSubdirectory("repository");
                    new ImageClassificationFixture().PatchVideo(model.FullName, PatchVideoAttention.Tubelets, true, mean);
                    await VerifyAsync(path, model.FullName, input, ct);
                }
            }
            else foreach (string repository in args)
                await VerifyAsync(work.CreateSubdirectory(Guid.NewGuid().ToString("N")), repository, input, ct);
        }
        finally { work.Delete(true); }
        Require(Tensor.TotalCount == baseline, "Video attention retained tensors.");
    }

    private static async Task VerifyAsync(DirectoryInfo path, string source, byte[] input, CancellationToken ct, bool export = false)
    {
        using var hub = new HubClient(new RepositoryFixture(source));
        var policy = new HubReadPolicy();
        var bundle = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision,
            ct, policy), policy, ct);
        var layout = bundle.Layout ?? throw new InvalidDataException("Missing video layout.");
        var network = layout.Network;
        var clip = network.PatchVideo ?? throw new InvalidDataException("Missing attention geometry.");
        string task = clip.Classes > 0 ? "video-classification" : "video-feature-extraction";
        Require(bundle.Supports(task) && bundle.Supports("video-feature-extraction") && clip.Blocks == network.Blocks &&
            network.IndependentWindows(task) == (clip.Independent && clip.NumFrames > 1), "Invalid video task, block count or window policy.");
        var limits = new PipelineRuntimeLimits { PrefillChunkTokens = clip.Tokens };
        var job = new PipelineJob(bundle.Repository, bundle.Revision, task, bundle.Bytes, [], [], 1, PipelineBundle.Runtime, limits);
        var parameters = new PipelineParameters(job, []);
        string video = Path.Combine(path.FullName, "input.video");
        File.WriteAllBytes(video, input);
        var model = path.CreateSubdirectory("model");
        await hub.MaterializeAsync(bundle, new(0, network.Blocks), policy, model.FullName, ct);
        var archive = new SafeTensorArchive(model.FullName);
        var config = Configuration.Read<VisionConfiguration>(model.FullName);
        var all = archive.Tensors.ToDictionary(t => t.Name, StringComparer.Ordinal);
        long downloaded = all.Values.Sum(t => t.Length);
        using var description = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(source, "config.json")));
        string projection = clip.Grid != null ? "embeddings.patch_embeddings.proj.weight" :
            clip.Sinusoidal ? "q_bias" : "embeddings.position_embeddings";
        Reject(() => TensorSchema.Bind(description.RootElement,
            all.Values.Where(t => !t.Name.EndsWith(projection, StringComparison.Ordinal)).ToArray()));
        if (clip.Grid != null)
            Require(!all.Keys.Any(key => key.Contains("predictor.", StringComparison.Ordinal)), "Unused predictor weights were sent.");
        string required = clip.Attention switch
        {
            PatchVideoAttention.Divided => ".temporal_dense.weight",
            PatchVideoAttention.Spatial => "embeddings.cls_token",
            PatchVideoAttention.Tubelets when clip.Grid != null => clip.Classes > 0 ? "pooler.query_tokens" : ".attention.key.weight",
            PatchVideoAttention.Tubelets => clip.Sinusoidal ? "v_bias" : "embeddings.cls_token",
            _ => "embeddings.time_embeddings"
        };
        Reject(() => TensorSchema.Bind(description.RootElement, all.Values.Where(t =>
            !t.Name.EndsWith(required, StringComparison.Ordinal)).ToArray()));
        Reject(() => PipelineRunner.Run(path.FullName, new(1, parameters with
        {
            Pipeline = job with { Limits = limits with { MaxImageSide = clip.ImageSize - 1 } }
        }), ct));

        var full = PipelineRunner.Run(path.FullName, new(1, parameters), ct);
        float[] reference;
        using (var weights = new ModelWeights(archive, ct))
        {
            var context = new StageContext(path.FullName, model.FullName, weights, parameters, limits, ct);
            reference = clip.Grid == null ? Reference(context, clip) : GridReference(context, clip);
        }
        float direct = Compare(reference, FeatureMatrixOutputChecks.Inline(full, path.FullName), config, clip.Classes);
        if (clip.Classes > 0 && !export) await VerifyFeatureRoute(path, job, input, bundle, hub, policy, ct);
        File.Delete(video);
        model.Delete(true);
        var tiled = limits with { PrefillChunkTokens = clip.Grid == null ? 3 : Math.Clamp(clip.Heads / 2, 1, 3) };
        var workspace = clip.Workspace(tiled.PrefillChunkTokens, input.Length, tiled.SourcePixels, clip.Classes == 0);
        int windows = clip.Independent ? Math.Min(3, clip.NumFrames) : 1;
        var stages = PipelinePlanner.PlaceBlocks(layout, 256L << 20, long.MaxValue, clip.Blocks, clip.Blocks, workspace, windows > 1)
            .Select(s => new PipelineStage(s.Range.Start, s.Range.Count, s.MemoryBytes, s.DownloadBytes)
                { StreamFromBytes = clip.Grid == null ? 0 : 1 }).ToArray();
        Require(stages.Length == clip.Blocks, "A video layer boundary was skipped.");
        string Local(string name) => path.CreateSubdirectory(name).FullName;
        var chain = new OfflineStageChain(job with { Limits = tiled }, [], stages, windows, 1, export, Local,
            work => File.WriteAllBytes(Path.Combine(work, "input.video"), input));
        for (int i = 0; i < stages.Length; i++)
        {
            var range = new LayerRange(stages[i].First, stages[i].Count);
            string folder = Local($"weights-stage-{i}");
            await hub.MaterializeAsync(bundle, range, policy, folder, ct);
            foreach (var t in new SafeTensorArchive(folder).Tensors)
                Require(network.Includes(t.Name, range) && all.Remove(t.Name, out var item) && t.Length == item.Length,
                    "Repeated or unassigned video tensor.");
            long previous = chain.ActivationBytes;
            var result = chain.Run(i, folder, export, ct);
            var physical = clip.Independent ? clip with { NumFrames = Math.Min(clip.NumFrames, VideoFixture.FrameCount) } : clip;
            Require(chain.Branches == windows && chain.ActivationBytes - previous == physical.TransferBytes(range.End - 1, windows),
                "Incorrect video transfer.");
            if (i + 1 < stages.Length) continue;
            Require(all.Count == 0, "Missing video weights.");
            float error = Compare(reference, FeatureMatrixOutputChecks.Inline(result, Local($"stage-{i}-0")), config, clip.Classes);
            Console.WriteLine($"PASS {clip.Attention} {task}, {clip.NumFrames} frames, {clip.Tokens} tokens, " +
                $"{stages.Length} stages, {windows} windows, {downloaded} B weights, {chain.ActivationBytes} B activation, " +
                $"single {full.Seconds:F3}s vs cumulative {chain.Seconds:F3}s, dense errors {direct:E4} and {error:E4}.");
        }
    }

    private static float Compare(float[] expected, PipelineReply reply, VisionConfiguration config, int labels)
    {
        var result = reply.Json ?? throw new InvalidDataException("Missing video output.");
        if (config.PatchVideo is { Independent: true } clip)
        {
            Require(result.GetArrayLength() == clip.NumFrames, "Missing independent video output.");
            int size = expected.Length / clip.NumFrames;
            return result.EnumerateArray().Select((frame, i) => CompareFrame(expected.AsSpan(i * size, size).ToArray(),
                frame, config, labels)).Max();
        }
        return CompareFrame(expected, result, config, labels);
    }

    private static float CompareFrame(float[] expected, JsonElement result, VisionConfiguration config, int labels)
    {
        float[] actual;
        if (labels == 0)
            actual = result.EnumerateArray().SelectMany(row => row.EnumerateArray().Select(v => v.GetSingle())).ToArray();
        else
        {
            var sorted = Enumerable.Range(0, labels).OrderByDescending(i => expected[i]).Take(5).ToArray();
            Require(result.EnumerateArray().Select(v => v.GetProperty("label").GetString()).SequenceEqual(sorted.Select(config.Label)),
                "Inconsistent video classification.");
            actual = result.EnumerateArray().Select(v => v.GetProperty("score").GetSingle()).ToArray();
            expected = sorted.Select(i => expected[i]).ToArray();
        }
        Require(expected.Length == actual.Length && actual.Length > 0, "Mismatched video shape.");
        float error = expected.Zip(actual, (a, b) => Math.Abs(a - b)).Max();
        Require(error < 1e-5f && actual.All(float.IsFinite), $"Video reference mismatch {error:E4}.");
        return error;
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
        throw new InvalidDataException("An invalid video model was accepted.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
