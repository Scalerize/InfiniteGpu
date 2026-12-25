using System.Diagnostics;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

internal static partial class MediaPromptChecks
{
    internal static async Task ProjectAsync(string[] args, CancellationToken ct)
    {
        if (args is not [var source, var task, var input, var output, var parts, var chunk, var branches, .. var options] ||
            options is not ([] or ["--capture"] or ["--indexed"]) ||
            task is not ("image-text-to-text" or "video-text-to-text" or "automatic-speech-recognition"))
            throw new ArgumentException("Expected checkpoint, task, input, fresh output, stage count, chunk size, windows [--capture|--indexed].");
        if (Directory.Exists(output) || File.Exists(output)) throw new ArgumentException("Expected a fresh projection folder.");
        set_num_threads(1);
        using var hub = new HubClient(new RepositoryFixture(source));
        var policy = new HubReadPolicy();
        var catalog = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
            RepositoryFixture.Revision, ct), policy, ct);
        var bundle = catalog.ForTask(task, Count);
        var network = bundle.Network!;
        var limits = new PipelineRuntimeLimits { PrefillChunkTokens = int.Parse(chunk) };
        bool video = task == "video-text-to-text";
        if (network.Gated?.VisionConfig is { } axial) limits = MeasureSource(axial, limits, input, video);
        if (network.GridPrompt is { } visual) limits = MeasureSource(visual, limits, input, video);
        var layout = network.GridPrompt is { } grid ? MediaLayout.ForGrid(grid, video, catalog.Markers)
            : network.Hybrid is { } path ? MediaLayout.ForHybrid(path, catalog.Markers)
            : MediaLayout.ForGated(network.Gated!, video ? limits.VideoFramesPerPrompt : 0, limits.InputGridRows);
        int boundary = layout.Boundary, stages = int.Parse(parts), windows = int.Parse(branches);
        if (stages < 2 || stages > boundary || windows < 1 || windows > limits.MaxParallelWindows ||
            limits.PrefillChunkTokens < 1) throw new ArgumentOutOfRangeException(nameof(args));
        var weights = bundle.Index!.Where(t => network.Includes(t.Name, new(0, boundary))).ToArray();
        var archive = options is ["--indexed"] ? new SafeTensorArchive(source, policy.MaxHeaderBytes, policy.MaxFiles) : null;
        long sourceBytes = new FileInfo(input).Length;
        var budget = network.GridPrompt is { } prompt ? VisualBudget(bundle.Layout!, prompt, limits, sourceBytes, video)
            : network.Gated is { } gated ? VisualBudget(bundle.Layout!, gated, limits, sourceBytes, video) : null;
        Console.WriteLine($"{task} {boundary} media blocks, {weights.Length} tensors {weights.Sum(t => t.Length)}B, " +
            $"width {layout.Width}, {limits.PrefillChunkTokens} rows per tile");
        var job = new PipelineJob(bundle.Repository, bundle.Revision, task, 0, [], [], Count, PipelineBundle.Runtime, limits);
        string file = layout.Kind switch
        {
            MediaKind.Audio => "input.audio",
            MediaKind.Video or MediaKind.GatedVideo => "input.video",
            _ => "input.image"
        };
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Project-");
        try
        {
            var reference = await ForwardAsync(1, 1);
            var result = await ForwardAsync(stages, windows);
            if (reference.Digest != result.Digest)
                throw new InvalidDataException("A layer cut or a temporal split changed the media projection.");
            if (task == "video-text-to-text" && windows > 1 && result.Files.Length < 2)
                throw new InvalidDataException("The selected video did not split into independent groups.");
            var folder = Directory.CreateDirectory(output);
            long bytes = 0;
            for (int i = 0; i < result.Files.Length; i++)
            {
                string name = Path.Combine(folder.FullName, MediaInput.FileName(0, i));
                File.Copy(result.Files[i], name);
                bytes += new FileInfo(name).Length;
            }
            using var media = new ProjectedMedia(folder.FullName, 0, new(layout, result.Files.Length, bytes), layout.Positions);
            var spans = media.Index(ct);
            Console.WriteLine($"PASS {task} exact {spans.Length} groups, {spans.Sum(s => s.Rows)} rows, {bytes}B, " +
                $"SHA-256 excluding IGPA headers {result.Digest}");
        }
        finally { temp.Delete(true); }

        async Task<(string Digest, string[] Files)> ForwardAsync(int count, int groups)
        {
            bool capture = options is ["--capture"] && count > 1;
            var work = capture ? Directory.CreateDirectory(output) : temp.CreateSubdirectory($"parts-{count}");
            string Local(string name) => work.CreateSubdirectory(name).FullName;
            var plan = new PipelineStage[count + 1];
            for (int i = 0; i < count; i++)
            {
                int first = i * boundary / count;
                int length = (i + 1) * boundary / count - first;
                var part = budget?.Invoke(first, length) ?? new(first, length, 0, 0);
                plan[i] = part with { StreamFromBytes = 1 };
            }
            plan[^1] = new(boundary, network.Blocks - boundary, 0, 0);
            var chain = new OfflineStageChain(job, [], plan, groups, 1, capture, Local, dir => File.Copy(input, Path.Combine(dir, file)));
            var remaining = weights.ToDictionary(w => w.Name);
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < count; i++)
            {
                var stage = plan[i];
                var range = new LayerRange(stage.First, stage.Count);
                string model = Local($"weights-stage-{i}");
                SafeTensorArchive? selected = null;
                if (archive == null) await hub.MaterializeAsync(bundle, range, policy.ForWorker(null), model, ct);
                else
                {
                    // Resolve the same per-stage metadata but reference only the assigned
                    // ranges in the original checkpoint, without a second copy of its weights.
                    var metadata = HubClient.StageFiles(bundle, range).Where(f => f.Name != "model.safetensors").ToArray();
                    if (metadata.Any(HubClient.IsCheckpointSource) || metadata.Sum(f => f.Bytes) > policy.MaxMetadataBytes)
                        throw new InvalidDataException("Expected metadata for a compact stage.");
                    foreach (var file in metadata)
                        await hub.DownloadAsync(bundle, file, Path.Combine(model, file.Name), ct);
                    var names = weights.Where(t => network.Includes(t.Name, range))
                        .Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
                    selected = archive.Select(names.Contains);
                }
                var actual = selected ?? new SafeTensorArchive(model);
                foreach (var t in actual.Tensors)
                    if (!remaining.Remove(t.Name, out var item) || item.Length != t.Length || !network.Includes(t.Name, range) ||
                        selected != null && (item.DType != t.DType || !item.Dimensions.SequenceEqual(t.Dimensions)))
                        throw new InvalidDataException("Missing, repeated or unrelated media weights.");
                Console.WriteLine($"  [{range.Start},{range.End}) {actual.Tensors.Count} tensors, {actual.Tensors.Sum(t => t.Length)}B");
                var reply = chain.Run(i, model, true, ct, archive: selected);
                if (reply.Format != "igpa") throw new InvalidDataException("Expected a handoff to the decoder.");
            }
            if (remaining.Count != 0) throw new InvalidDataException("Missing media tensors.");
            string[] files = Enumerable.Range(0, chain.Branches).Select(i =>
                Path.Combine(Local($"stage-{count - 1}-{i}"), "result.bin")).ToArray();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[65536];
            foreach (string part in files)
            {
                await using var stream = File.OpenRead(part);
                ActivationStream.ValidateHeader(stream, boundary, (long)limits.MaxActivationMiB << 20);
                int read;
                while ((read = await stream.ReadAsync(buffer, ct)) > 0) hash.AppendData(buffer, 0, read);
            }
            using var process = Process.GetCurrentProcess();
            Console.WriteLine($"  {count} stages x {chain.Branches} branches, compute and local I/O {chain.Seconds:F3}s, " +
                $"including staging {timer.Elapsed.TotalSeconds:F3}s, process peak {process.PeakWorkingSet64 >> 20} MiB");
            return (Convert.ToHexString(hash.GetHashAndReset()), files);
        }
    }
}
