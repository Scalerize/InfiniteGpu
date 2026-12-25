using System.Globalization;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using SkiaSharp;

internal static partial class TransferAudit
{
    private sealed record SpatialRun(string Image, string Destination, int[] Capacities, int RuntimeMiB, int Margin,
        int Maximum, int Requested = 0, int Threads = 1, int Take = int.MaxValue, bool Resume = false,
        string? References = null)
    {
        internal static SpatialRun Read(string[] args, DirectoryInfo work)
        {
            SpatialRun run;
            string[] options;
            if (args is ["--run-fixture", var output, .. var flags])
            {
                run = new(Path.Combine(work.FullName, "input.image"), output, [512, 504], 256, 15, 256, 3);
                options = flags;
            }
            else if (args is [var settings, _, _, _, "--run", var image, var destination, var capacities, .. var extra])
            {
                using var root = JsonDocument.Parse(File.ReadAllBytes(settings),
                    new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                var policy = root.RootElement.GetProperty("TaskLimits").GetProperty("Pipelines");
                run = new(image, destination, capacities.Split(',').Select(Positive).ToArray(),
                    policy.GetProperty("RuntimeMiB").GetInt32(), policy.GetProperty("AllocationMarginPercent").GetInt32(),
                    policy.GetProperty("MaxStages").GetInt32());
                options = extra;
            }
            else throw new ArgumentException("Expected settings, Hub cache, repository, revision, --run, image, destination and worker MiB.");
            for (int i = 0; i < options.Length; ++i)
            {
                if (options[i] == "--resume")
                {
                    run = run with { Resume = true };
                    continue;
                }
                if (i + 1 == options.Length) throw new ArgumentException("Missing spatial run option value.");
                string name = options[i];
                string text = options[++i];
                if (name == "--prepare")
                {
                    if (!Directory.Exists(text)) throw new DirectoryNotFoundException(text);
                    run = run with { References = text };
                    continue;
                }
                // A zero-step export records the placement for a separate, isolated replay.
                int value = name == "--take" && text == "0" ? 0 : Positive(text);
                run = name switch
                {
                    "--threads" => run with { Threads = value },
                    "--stages" => run with { Requested = value },
                    "--take" => run with { Take = value },
                    _ => throw new ArgumentException("Unknown spatial run option.")
                };
            }
            if (run.References != null && (run.Resume || run.Take != int.MaxValue))
                throw new ArgumentException("Preparing an isolated replay requires a fresh, complete plan.");
            if (run.Resume != Directory.Exists(run.Destination))
                throw new IOException("Use a new destination or --resume with a prior export.");
            return run;

            static int Positive(string value) =>
                int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0
                    ? n : throw new ArgumentException("Expected a positive integer.");
        }
    }

    private static async Task RunSpatialAsync(string[] args, CancellationToken ct)
    {
        var work = Directory.CreateTempSubdirectory("InfiniteGPU-SpatialRun-");
        try
        {
            var run = SpatialRun.Read(args, work);
            var fixture = args[0] == "--run-fixture" ? SpatialRepositoryFixture.Create(work)
                : SpatialRepositoryFixture.Read(args[0], args[1], args[2], args[3]);
            var handler = new RepositoryFixture(fixture.Main, fixture.Components);
            var observer = new Observer("/", handler);
            using var hub = new HubClient(observer);
            var bundle = await hub.MeasureAsync(await hub.InspectAsync(fixture.Model, fixture.Main.Revision,
                ct, fixture.Policy), fixture.Policy, ct);
            var audit = new SpatialAudit(work, hub, observer, handler, bundle, fixture);
            await audit.ExportAsync(run, ct);
        }
        finally { work.Delete(true); }
    }

    private sealed partial class SpatialAudit
    {
        private const long MiB = 1L << 20;
        private sealed record Schedule(PipelineJob Job, PipelineStage[] Stages, int[] Worker, int[] Capacities,
            int Threads, string ImageSha256);

        private Schedule Plan(SpatialRun run)
        {
            var layout = _layout.WithAllocationMargin(run.Margin);
            var model = layout.Network.Spatial ?? throw new InvalidDataException("A composite 3D model is required.");
            var image = SKBitmap.DecodeBounds(run.Image);
            long pixels = (long)image.Width * image.Height;
            if (image.Width < 1 || image.Height < 1 || pixels > _limits.MaxImagePixels)
                throw new InvalidDataException("Image exceeds the input policy.");
            long bytes = new FileInfo(run.Image).Length;
            // Keep replays deterministic even when normal jobs use a random seed.
            var limits = _limits with { InputPixels = (int)pixels, DiffusionSeed = _limits.DiffusionSeed ?? 1234567L };
            var devices = run.Capacities.Select((m, i) => new PipelineDevice(
                new Guid(i + 1, 0, 0, new byte[8]), m * MiB, 64L << 30, 20, 200, 1, false)).ToArray();
            long[] Workspace(int tile) => model.Workspace(tile, limits.MaxOutputMiB, pixels, bytes, layout.Blocks[0].Resident);
            long disk = (limits.MaxOutputMiB + 2L * limits.MaxActivationMiB) * MiB;
            var planner = new DevicePlanner(layout, run.RuntimeMiB * MiB, Workspace(limits.PrefillChunkTokens), devices, disk, bytes);
            long? Transfer(int block)
            {
                long n = model.TransferBytes(block, limits.MaxOutputMiB);
                return n > 0 && n <= limits.MaxActivationMiB * MiB ? n : null;
            }
            var selection = planner.PlanWithTiles(0, run.Requested, run.Maximum, 1,
                new GenerationBudget(layout.Network.Positions, 1, limits.PrefillChunkTokens), Workspace, Transfer);
            limits.PrefillChunkTokens = selection.PrefillChunkTokens;
            var workers = new int[selection.Stages.Length];
            var stages = selection.Stages.Select((placement, i) =>
            {
                var stage = placement.Stage;
                int index = Array.FindIndex(devices, d => d.Id == placement.PreferredDevice);
                if (index < 0 || stage.MemoryBytes > devices[index].MemoryBytes ||
                    stage.Range.End < model.Blocks && Transfer(stage.Range.End - 1) == null)
                    throw new InvalidDataException("The selected stage exceeds its memory or transfer budget.");
                workers[i] = index;
                return LinearStage(placement, layout, limits);
            }).ToArray();
            Console.WriteLine($"{model.Image.Blocks}+{model.Generator.BlockCount}+{model.Decoder.BlockCount} blocks, " +
                $"{stages.Length} placements, {image.Width}×{image.Height}, tile {limits.PrefillChunkTokens}, seed {limits.DiffusionSeed}.");
            return new(_job with { Limits = limits }, stages, workers, run.Capacities, run.Threads, Digest(run.Image));
        }
    }
}
