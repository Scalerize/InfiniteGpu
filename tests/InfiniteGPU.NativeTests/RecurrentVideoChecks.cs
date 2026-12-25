using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static class RecurrentVideoChecks
{
    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        if (args.Length > 1) throw new ArgumentException("Expected recurrent-video [local repository].");
        set_num_threads(1);
        long baseline = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-RecurrentVideo-");
        try
        {
            var bytes = VideoFixture.Bytes();
            if (args.Length == 1) await VerifyAsync(root.FullName, args[0], bytes, false, ct);
            else foreach (bool projected in new[] { false, true })
            {
                string run = Directory.CreateDirectory(Path.Combine(root.FullName, projected ? "projected" : "plain")).FullName;
                string repository = Path.Combine(run, "repository");
                RecurrentVideoFixture.Create(repository, projected);
                ValidateSchema(repository);
                await VerifyAsync(run, repository, bytes, true, ct);
            }
        }
        finally { root.Delete(true); }
        Require(Tensor.TotalCount == baseline, "Video runner retained tensors.");
    }

    private static void ValidateSchema(string repository)
    {
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(repository, "config.json")));
        var tensors = new SafeTensorArchive(repository).Tensors;
        Reject(() => TensorSchema.Bind(config.RootElement, tensors.Where(t => !t.Name.EndsWith("weight_hh_l0",
            StringComparison.Ordinal)).ToArray()));
        Reject(() => TensorSchema.Bind(config.RootElement, tensors.Where(t => !t.Name.EndsWith(".conv2.weight",
            StringComparison.Ordinal)).ToArray()));
        Reject(() => TensorSchema.Bind(default, tensors));
        var encoder = TensorSchema.Bind(config.RootElement, tensors.Where(t =>
            !t.Name.StartsWith("fc.", StringComparison.Ordinal) && !t.Name.StartsWith("classifier.", StringComparison.Ordinal)).ToArray());
        Require(encoder.Program.Supports("video-feature-extraction") && !encoder.Program.Supports("video-classification"),
            "The classifier-free checkpoint exposed a classification task.");
    }

    private static async Task VerifyAsync(string folder, string source, byte[] input, bool synthetic, CancellationToken ct)
    {
        using var hub = new HubClient(new RepositoryFixture(source));
        var policy = new HubReadPolicy();
        var bundle = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct),
            policy, ct);
        var layout = bundle.Layout ?? throw new InvalidDataException("Missing video layout.");
        var network = layout.Network;
        var video = network.RecurrentVideo ?? throw new InvalidDataException("Missing recurrent video shape.");
        Require(video.Blocks == network.Blocks && bundle.Supports("video-classification"), "Invalid video binding.");
        bool independent = network.IndependentWindows("video-classification");
        Require(independent == (video.Recurrent.Length == 1), "Partial recurrent sequences cannot be independent.");
        var limits = new PipelineRuntimeLimits { PrefillChunkTokens = synthetic ? 3 : 256 };
        var job = new PipelineJob(bundle.Repository, bundle.Revision, "video-classification", bundle.Bytes, [], [], 1,
            PipelineBundle.Runtime, limits);
        int threads = synthetic ? 1 : 2;
        string whole = Path.Combine(folder, "whole");
        string complete = Directory.CreateDirectory(Path.Combine(whole, "model")).FullName;
        await hub.DownloadStageAsync(bundle, new(0, network.Blocks), policy, complete, ct);
        File.WriteAllBytes(Path.Combine(whole, "input.video"), input);
        var parameters = new PipelineParameters(job, []);
        var full = PipelineRunner.Run(whole, new(threads, parameters), ct);
        Require(full.Json.HasValue, "Missing video classification.");
        var archive = new SafeTensorArchive(complete);
        var remaining = archive.Tensors.ToDictionary(t => t.Name, StringComparer.Ordinal);
        long total = remaining.Values.Sum(t => t.Length);
        Console.WriteLine($"Single worker {video.NumFrames} samples, {video.Blocks} blocks, {total} B, {full.Seconds:N3} s.");
        if (synthetic) CompareReference(whole, complete, archive, parameters, video, limits, full, ct);

        var workspace = video.Workspace(input.Length, limits.MaxImagePixels);
        var stages = independent
            ? PipelinePlanner.PlaceBlocks(layout, 0, long.MaxValue, 4, video.Blocks, workspace, true)
                .Select(s => new PipelineStage(s.Range.Start, s.Range.Count, s.MemoryBytes, s.DownloadBytes)).ToArray()
            : Enumerable.Range(0, video.Blocks).Select(i => new PipelineStage(i, 1, workspace[i], layout.Blocks[i].Transfer)).ToArray();
        Require(stages.Any(s => s.First > 1 && s.First < video.FirstRecurrent), "Missing cut within the visual encoder.");
        int windows = independent ? 3 : 1;
        string[] files = [];
        double elapsed = 0;
        long transfer = 0;
        for (int i = 0; i < stages.Length; ++i)
        {
            string root = Path.Combine(folder, $"stage-{i}");
            string model = Directory.CreateDirectory(Path.Combine(root, "model")).FullName;
            var range = new LayerRange(stages[i].First, stages[i].Count);
            await hub.DownloadStageAsync(bundle, range, policy, model, ct);
            var part = new SafeTensorArchive(model);
            foreach (var t in part.Tensors)
                Require(network.Includes(t.Name, range) && remaining.Remove(t.Name, out var item) && t.Length == item.Length,
                    "Repeated or unassigned video tensor.");
            var partition = new PipelinePartition(stages, i, MaxWindows: windows);
            PipelineReply Run(PipelinePartition slice)
            {
                var reply = PipelineRunner.Run(root, new(threads, parameters with { Partition = slice }), ct);
                elapsed += reply.Seconds;
                return reply;
            }

            var time = elapsed;
            if (i == 0)
            {
                File.WriteAllBytes(Path.Combine(root, "input.video"), input);
                var reply = Run(partition);
                Require(reply.Format == "igpa" && (reply.Windows ?? 1) == windows, "Incorrect video windows.");
                files = Enumerable.Range(0, windows).Select(j =>
                    Path.Combine(root, windows == 1 ? "result.bin" : $"result.{j}.bin")).ToArray();
            }
            else if (i + 1 == stages.Length)
            {
                Require(remaining.Count == 0, "Missing video weights.");
                Install(files, root);
                if (windows > 1)
                {
                    var inputs = files.Select(file => new PipelineActivation("local", "", new FileInfo(file).Length)).ToArray();
                    partition = partition with { Join = inputs };
                    Install(files.Reverse().ToArray(), root);
                    Reject(() => Run(partition));
                    Install(files, root);
                }
                var answer = Run(partition);
                var first = full.Json!.Value.EnumerateArray().ToArray();
                var last = answer.Json!.Value.EnumerateArray().ToArray();
                Require(first.Length == last.Length && first.Length > 0, "Inconsistent video scores.");
                float error = 0;
                for (int label = 0; label < first.Length; ++label)
                {
                    Require(first[label].GetProperty("label").GetString() == last[label].GetProperty("label").GetString(),
                        "Partitioning changed video labels.");
                    error = Math.Max(error, Math.Abs(first[label].GetProperty("score").GetSingle() - last[label].GetProperty("score").GetSingle()));
                }
                Require(error < 1e-5f, $"Partitioning changed video scores by {error:E4}.");
                Console.WriteLine($"[{range.Start}..{range.End}) {part.Tensors.Sum(t => t.Length)} B weights, {elapsed - time:N3} s.");
                Console.WriteLine($"PASS {stages.Length} stages, {windows} ordered {(windows == 1 ? "window" : "windows")}, {transfer} B intermediate, " +
                    $"{elapsed:N3} s cumulative, max score difference {error:E4}, output {answer.Json}.");
                continue;
            }
            else
            {
                for (int j = 0; j < windows; ++j)
                {
                    Install([files[j]], root);
                    var reply = Run(partition with { Window = windows == 1 ? null : new(0, 1, j, windows) });
                    Require(reply.Format == "igpa", "Missing visual activation.");
                    files[j] = Path.Combine(root, $"window-{j}.bin");
                    File.Move(Path.Combine(root, "result.bin"), files[j]);
                }
            }

            long bytes = files.Sum(f => new FileInfo(f).Length);
            Require(bytes <= video.TransferBytes(range.End - 1) + 9L * (windows - 1), "Underestimated activation.");
            transfer += bytes;
            Console.WriteLine($"[{range.Start}..{range.End}) {part.Tensors.Sum(t => t.Length)} B weights, " +
                $"{bytes} B out, {elapsed - time:N3} s.");
        }
    }

    private static void CompareReference(string root, string model, SafeTensorArchive archive, PipelineParameters parameters,
        RecurrentVideoGeometry video, PipelineRuntimeLimits limits, PipelineReply reply, CancellationToken ct)
    {
        using var inference = inference_mode();
        using var scope = NewDisposeScope();
        using var weights = new ModelWeights(archive, ct);
        var stage = new StageContext(root, model, weights, parameters, limits, ct);
        var expected = new RecurrentVideoReference(stage, video).Probabilities();
        var scores = reply.Json!.Value.EnumerateArray().ToDictionary(v => v.GetProperty("label").GetString()!,
            v => v.GetProperty("score").GetSingle());
        float error = Math.Max(Math.Abs(scores["left"] - expected[0]), Math.Abs(scores["right"] - expected[1]));
        Require(error < 1e-5, $"Difference against independent scalar recurrence {error:E3}.");
        Console.WriteLine($"PASS independent convolution groups and scalar recurrence, max error {error:E3}.");
    }

    private static void Install(string[] files, string directory)
    {
        for (int i = 0; i < files.Length; ++i)
            File.Copy(files[i], Path.Combine(directory, files.Length == 1 ? "input.activation" : $"input.{i}.activation"), true);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
        throw new InvalidDataException("Malformed recurrent model or timeline was accepted.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
