using System.Diagnostics;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static partial class TransferAudit
{
    // Use this path when keeping an unpartitioned reference would exceed host
    // memory. The isolated replay still compares every transfer and final byte.
    internal static async Task VerifyVideoAsync(string[] args, CancellationToken ct)
    {
        if (args is not [var snapshot, var destination, var ram, var threadsText, .. var options] ||
            !int.TryParse(threadsText, out int threads) || threads < 1 ||
            Directory.Exists(destination))
            throw new ArgumentException("Expected bounded snapshot new_directory ram_MiB[,ram_MiB...] threads " +
                "[stages] [--settings file] [--codec MiB] [--tile tokens] [--clip file] [--plan|--stem].");
        const long mib = 1 << 20;
        var (requested, clipPath, planOnly, stemOnly, settings, limits) = VideoRun.Read(options);
        var devices = ram.Split(',').Select((text, i) => new PipelineDevice(
            new(i + 1, 0, 0, new byte[8]), checked(long.Parse(text) * mib), long.MaxValue, 10, 100, 1, false)).ToArray();
        if (devices.Any(d => d.MemoryBytes <= 0)) throw new ArgumentOutOfRangeException(nameof(args));
        long baseline = Tensor.TotalCount;
        set_num_threads(threads);
        var observer = new Observer($"/{RepositoryFixture.Repository}/resolve/{RepositoryFixture.Revision}/",
            new RepositoryFixture(snapshot));
        using var hub = new HubClient(observer);
        var policy = new HubReadPolicy(limits.MaxHeaderMiB << 20, limits.MaxMetadataMiB << 20,
            limits.MaxHubFiles, limits.PinnedComponents);
        var bundle = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
            RepositoryFixture.Revision, ct, policy), policy, ct);
        var layout = bundle.Layout?.WithAllocationMargin(settings.AllocationMarginPercent)
            ?? throw new InvalidDataException("A video layout is required.");
        var network = layout.Network;
        var video = network.PatchVideo ?? throw new InvalidDataException("A patch video is required.");
        string task = video.Classes == 0 ? "video-feature-extraction" : "video-classification";
        if (!bundle.Supports(task) || video.Independent || requested > network.Blocks)
            throw new InvalidDataException("Expected an ordered joint video pass.");
        var sources = bundle.Files.Where(HubClient.IsCheckpointSource).ToDictionary(f => f.Name);
        var index = bundle.Index!.Select(t => t with { File = sources[t.File].Remote }).ToArray();
        long headers = observer.Validate(index, [], sources.Values);
        var selected = index.Where(t => network.Includes(t.Name, new(0, network.Blocks))).ToArray();
        long payload = selected.Sum(t => t.Length);

        if (clipPath != null && new FileInfo(clipPath).Length > limits.MaxVideoMiB * mib)
            throw new InvalidDataException("Video fixture exceeds MaxVideoMiB.");
        byte[] clip = clipPath == null ? VideoFixture.Bytes() : await File.ReadAllBytesAsync(clipPath, ct);
        long[] Workspace(int tile)
        {
            var bytes = video.Workspace(tile, clip.Length, limits.SourcePixels, video.Classes == 0);
            // Match PipelineSchedule for the opening video stage. The input fixture has
            // a known frame size, independently checked by the worker after opening.
            bytes[0] = checked(bytes[0] + settings.VideoCodecMiB * mib);
            return bytes;
        }
        long disk = (limits.MaxOutputMiB + 2L * limits.MaxActivationMiB) * mib;
        var planner = new DevicePlanner(layout, settings.RuntimeMiB * mib, Workspace(limits.PrefillChunkTokens),
            devices, disk, clip.Length);
        int maximum = requested > 0 ? requested : Math.Min(settings.MaxStages, network.Blocks);
        var plan = planner.PlanWithTiles(0, requested, maximum, 1, new(network.Positions, 1,
            limits.PrefillChunkTokens), Workspace, i => video.TransferBytes(i),
            maximumTransfer: limits.MaxActivationMiB * mib);
        if (plan.Stages.Length < 2 || requested > 0 && plan.Stages.Length != requested ||
            plan.Stages.Any(s => s.Stage.MemoryBytes > s.MemoryLimit))
            throw new InvalidDataException("Expected a split between eligible workers.");
        var stages = plan.Stages.Select(p => LinearStage(p, layout, limits)).ToArray();
        var job = new PipelineJob(bundle.Repository, bundle.Revision, task, bundle.Bytes, [], [], 1,
            PipelineBundle.Runtime, limits with { PrefillChunkTokens = plan.PrefillChunkTokens });
        Console.WriteLine($"{video.NumFrames} samples, {video.Tokens}×{video.Width}, tile {plan.PrefillChunkTokens}, " +
            $"{stages.Length} placements, {headers} B inspection, {payload} B weights for {devices.Sum(d => d.MemoryBytes)} B RAM.");
        var scratch = Workspace(plan.PrefillChunkTokens);
        Console.WriteLine($"{settings.RuntimeMiB} MiB runtime, {settings.VideoCodecMiB} MiB codec, " +
            $"{settings.AllocationMarginPercent}% allocation margin, {limits.SourcePixels} source pixels, " +
            $"first scratch {scratch[0] / (double)mib:F2} MiB, final scratch {scratch[^1] / (double)mib:F2} MiB.");
        if (planOnly)
        {
            for (int i = 0; i < stages.Length; i++)
            {
                var placement = plan.Stages[i];
                var range = placement.Stage.Range;
                int id = Array.FindIndex(devices, d => d.Id == placement.PreferredDevice);
                Console.WriteLine($"[{range.Start},{range.End}) on device {id + 1}, " +
                    $"{stages[i].MemoryBytes / (double)mib:F2}/{placement.MemoryLimit / mib} MiB, " +
                    $"including {stages[i].MatrixWorkspaceBytes} B optional matrix workspace.");
            }
            return;
        }
        if (stemOnly && stages[0].Count != 1)
            throw new InvalidDataException("The selected plan does not isolate video decoding and patch embedding.");
        var path = Directory.CreateDirectory(destination);
        string Local(string part) => path.CreateSubdirectory(part).FullName;
        var chain = new OfflineStageChain(job, [], stages, 1, threads, true, Local,
            work => File.WriteAllBytes(Path.Combine(work, "input.video"), clip));
        var pending = selected.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        long traffic = 0;
        var timer = Stopwatch.StartNew();
        for (int i = 0; i < stages.Length; i++)
        {
            var range = plan.Stages[i].Stage.Range;
            int id = Array.FindIndex(devices, d => d.Id == plan.Stages[i].PreferredDevice);
            var expected = selected.Where(t => network.Includes(t.Name, range)).ToArray();
            long bytes = expected.Sum(t => t.Length);
            if (id < 0 || bytes + layout.MetadataBytes != stages[i].DownloadBytes ||
                expected.Any(t => !pending.Remove(t.Name))) throw new InvalidDataException("Unassigned or repeated weights.");
            string model = Local($"weights-stage-{i}");
            await hub.MaterializeAsync(bundle, range, policy, model, ct);
            var archive = new SafeTensorArchive(model);
            VerifyArchive(archive, expected, snapshot);
            traffic += observer.Validate(index, expected, sources.Values);
            long previous = chain.ActivationBytes;
            Console.WriteLine($"[{range.Start},{range.End}) on device {id + 1}, {bytes} B selected, " +
                $"{stages[i].MemoryBytes / (double)mib:F2} MiB, matrix workspace {stages[i].MatrixWorkspaceBytes} B, " +
                $"stream from {stages[i].StreamFromBytes} B.");
            var reply = chain.Run(i, model, true, ct, archive: archive);
            if (chain.ActivationBytes - previous != video.TransferBytes(range.End - 1))
                throw new InvalidDataException("Unexpected video transfer.");
            if (stemOnly)
            {
                if (Tensor.TotalCount != baseline) throw new InvalidDataException("Live stem tensors.");
                Console.WriteLine($"PASS isolated video stem, {traffic} HTTP weight-file bytes, {chain.ActivationBytes} B IGPA.");
                return;
            }
            if (i + 1 < stages.Length) continue;
            if (reply.Format == "json")
            {
                using var result = File.OpenRead(Path.Combine(Local($"stage-{i}-0"), "result.bin"));
                var matrix = await FeatureMatrixFile.InspectAsync(result, limits.MaxOutputMiB * mib, ct);
                if (video.Classes != 0 || matrix.Rows != video.Tokens || matrix.Width != video.Width)
                    throw new InvalidDataException("Incorrect final feature shape.");
                Console.WriteLine($"Features {matrix.Rows}×{matrix.Width}, {matrix.Bytes} B, SHA256 {matrix.Sha256}.");
            }
            else if (reply.Json == null) throw new InvalidDataException("No video output.");
        }
        if (pending.Count != 0 || Tensor.TotalCount != baseline) throw new InvalidDataException("Incomplete video pass.");
        Console.WriteLine($"PASS {task}, {selected.Length} unique tensors, {traffic} HTTP weight-file bytes, " +
            $"{chain.ActivationBytes} B IGPA, {chain.Seconds:F3}s compute, {timer.Elapsed.TotalSeconds:F3}s total.");
    }
}
