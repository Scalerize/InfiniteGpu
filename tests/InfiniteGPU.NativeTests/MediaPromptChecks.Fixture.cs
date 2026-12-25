using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using InfiniteGPU.Pipelines.Vision;
using SkiaSharp;
using static TorchSharp.torch;

internal static partial class MediaPromptChecks
{
    private const int Count = 3;
    private sealed record Row(MediaPrompt Prompt, float[] Values, int[] Ids, PipelineReply? Local, RotaryGridMap? Coordinates = null);

    private static async Task<Row[]> PrepareAsync(DirectoryInfo root, HubClient hub, bool visualOnly)
    {
        var policy = new HubReadPolicy();
        var catalog = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
            RepositoryFixture.Revision, default), policy, default);
        return visualOnly
            ? [await Project(0, "image-text-to-text", ""), await Project(1, "video-text-to-text", "v5")]
            : [await Project(0, "image-text-to-text", "v2 v6"), await Project(1, "video-text-to-text", ""),
                await Project(2, "automatic-speech-recognition", null)];

        async Task<Row> Project(int row, string task, string? text)
        {
            var bundle = catalog.ForTask(task, Count);
            var network = bundle.Network!;
            var limits = new PipelineRuntimeLimits { PrefillChunkTokens = 7 };
            if (network.Gated != null && task == "image-text-to-text")
            {
                limits = limits with { InputGridRows = network.Gated!.VisionConfig!.ImageGridRows(
                    limits.MaxImagePixels, limits.MaxImageSide, 8, 12) };
                if (limits.InputGridRows != 24) throw new InvalidDataException("Missing rectangular fixture grid.");
            }
            if (network.Gated != null && task == "video-text-to-text")
            {
                var tower = network.Gated.VisionConfig!;
                limits = limits with
                {
                    InputGridRows = tower.ImageGridRows(limits.MaxImagePixels, limits.MaxImageSide, video: true),
                    VideoFramesPerPrompt = Math.Min(limits.VideoFramesPerPrompt, tower.MaxFrames ?? int.MaxValue)
                };
                if (limits.InputGridRows != 36 || limits.VideoFramesPerPrompt != 6)
                    throw new InvalidDataException("Missing standalone temporal processor.");
            }
            var input = network.Hybrid is { } hybrid
                ? MediaPrompt.ForHybrid(hybrid, text, new(false), [])
                : network.GridPrompt is { } grid
                ? MediaPrompt.Create(MediaLayout.ForGrid(grid, task == "video-text-to-text", new(false)), text, [])
                : MediaPrompt.ForGated(network.Gated!, text, [], task == "video-text-to-text"
                    ? limits.VideoFramesPerPrompt : 0, limits.InputGridRows);
            var layout = input.Layout;
            int boundary = layout.Boundary;
            PipelineStage[] stages = [new(0, 1, 0, 0), new(1, boundary - 1, 0, 0),
                new(boundary, network.Blocks - boundary, 0, 0)];
            var job = new PipelineJob(bundle.Repository, bundle.Revision, task, 0, [], [], Count, PipelineBundle.Runtime, limits);
            var data = new Dictionary<string, JsonElement> { ["prompt"] = JsonSerializer.SerializeToElement(input.Text) };
            var folder = root.CreateSubdirectory($"row-{row}");
            string Stage(string name) => folder.CreateSubdirectory(name).FullName;
            string final = Stage("stage-2-0");
            PipelineReply? local = null;
            int parts = 1;
            var archive = new SafeTensorArchive(root.FullName);
            using var weights = new ModelWeights(archive, default);
            if (layout.Kind == MediaKind.Audio)
            {
                // Numerical projected features only. No waveform is created or consumed.
                string path = Stage("features");
                var write = new StageContext(path, root.FullName, weights, new(job, data, new(stages, 1)), limits, default);
                using (NewDisposeScope())
                using (var stream = new ActivationStream(write, true))
                using (var features = arange(13 * layout.Width, dtype: ScalarType.Float32).view(13, layout.Width))
                    stream.Write(features.div_(100));
                File.Move(write.OutputPath, Path.Combine(final, "input.activation"));
            }
            else
            {
                bool video = layout.Kind is MediaKind.Video or MediaKind.GatedVideo;
                string file = video ? "input.video" : "input.image";
                void Prepare(string path)
                {
                    if (!visualOnly) File.Copy(Path.Combine(root.FullName, file), Path.Combine(path, file));
                    else if (video) File.WriteAllBytes(Path.Combine(path, file), VideoFixture.Bytes());
                    else
                    {
                        using var bitmap = new SKBitmap(12, 8);
                        bitmap.Erase(SKColors.CornflowerBlue);
                        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                        File.WriteAllBytes(Path.Combine(path, file), png.ToArray());
                    }
                }
                var chain = new OfflineStageChain(job, data, stages, video ? 3 : 1, 1, false, Stage, Prepare);
                for (int i = 0; i < stages.Length; i++)
                {
                    var path = Stage($"weights-{i}");
                    await hub.MaterializeAsync(bundle, new(stages[i].First, stages[i].Count), policy, path, default);
                    local = chain.Run(i, path, false, default);
                }
                parts = chain.Branches;
                if (video && parts < 2) throw new InvalidDataException("Expected a split video.");
            }

            var files = new MediaFile[parts];
            for (int part = 0; part < parts; part++)
            {
                var source = Path.Combine(final, parts == 1 ? "input.activation" : $"input.{part}.activation");
                var name = MediaInput.FileName(row, part);
                File.Copy(source, Path.Combine(root.FullName, name));
                using var stream = File.OpenRead(source);
                files[part] = new(name, stream.Length, Convert.ToHexString(SHA256.HashData(stream)));
            }
            input = input with { Files = files };
            PipelineActivation[]? join = parts == 1 ? null : files.Select(f => new PipelineActivation("", "", f.Bytes)).ToArray();
            var read = new StageContext(final, root.FullName, weights, new(job, data, new(stages, 2, Join: join)), limits, default);
            return Reference(input, read, local);
        }
    }

    private static Row Reference(MediaPrompt input, StageContext stage, PipelineReply? local)
    {
        using var scope = NewDisposeScope();
        using var tokenizer = new CheckpointTokenizer(stage.Model, stage.Directory);
        using var source = new ActivationStream(stage, false);
        var values = new List<float>();
        var spans = new List<MediaSpan>();
        while (!source.End)
        {
            var frame = source.Read(input.Layout.VariableGrid ||
                input.Layout.Kind is MediaKind.Image or MediaKind.Video or MediaKind.GatedVideo ? 2 : 1);
            values.AddRange(MemoryMarshal.Cast<byte, float>(frame[0].bytes).ToArray());
            var grid = frame.Length == 1 ? default : HybridVisionGrid.Read(frame[1]);
            spans.Add(new(checked((int)frame[0].size(0)), frame.Length == 1 ? -1 : grid.Tenths,
                Height: grid.Height, Width: grid.Width));
        }
        var media = spans.ToArray();
        var ids = MediaPromptTokens.Encode(tokenizer, input.Layout, input.Text, int.MaxValue, media);
        if (local != null && local.InputUnits != ids.Length) throw new InvalidDataException("Different media prompt length.");
        var coordinates = input.Layout.Delimiters == null ? null : MediaPromptTokens.Coordinates(media, input.Layout.Merge);
        if (coordinates != null) CheckCoordinates(media, input.Layout, ids, coordinates, stage.Limits.PrefillChunkTokens);
        return new(input, values.ToArray(), ids, local, coordinates);
    }
}
