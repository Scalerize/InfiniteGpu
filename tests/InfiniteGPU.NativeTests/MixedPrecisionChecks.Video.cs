using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static partial class MixedPrecisionChecks
{
    private static async Task VideoAsync(DirectoryInfo root, HubClient hub, PipelineBundle bundle)
    {
        CheckGrid();
        const string task = "video-text-to-text";
        var network = bundle.Network!;
        var model = network.Gated!;
        if (!bundle.Supports(task) || !network.IndependentWindows(task)) throw new InvalidDataException("No video path.");
        var limits = new PipelineRuntimeLimits { PrefillChunkTokens = 2, VideoFramesPerPrompt = 8 };
        var video = VideoFixture.Bytes();
        var one = await Forward(1, [0], 1);
        var split = await Forward(1, [0, 1, 3, 4, 6, 8], 1);
        var generated = await Forward(3, [0], 1);
        var windows = await Forward(3, [0, 1, 2, 3, 4], 2);
        if (one.Text != split.Text || one.InputUnits != split.InputUnits || generated.Text != windows.Text ||
            generated.InputUnits != windows.InputUnits || generated.OutputUnits != windows.OutputUnits ||
            windows.OutputUnits != 3 || !windows.Text!.StartsWith(one.Text!, StringComparison.Ordinal))
            throw new InvalidDataException("A video cut or temporal window changed generation.");
        Console.WriteLine($"PASS 4 temporal groups, 2 parallel branches, 1/5/6 stages, {windows.InputUnits} input tokens, {windows.Text}.");

        async Task<PipelineReply> Forward(int count, int[] starts, int branches)
        {
            var directory = root.CreateSubdirectory($"video-{count}-{starts.Length}");
            string Local(string name) => directory.CreateSubdirectory(name).FullName;
            var stages = starts.Select((first, i) => new PipelineStage(first,
                (i + 1 == starts.Length ? network.Blocks : starts[i + 1]) - first, 0, 0)
                { StreamFromBytes = starts.Length > 1 ? ProjectionTiles.All : 0 }).ToArray();
            var job = new PipelineJob(bundle.Repository, bundle.Revision, task, bundle.Bytes, [], [], count,
                PipelineBundle.Runtime, limits);
            var chain = new OfflineStageChain(job, new() { ["prompt"] = JsonSerializer.SerializeToElement("v5 v31") },
                stages, branches, 1, false, Local, path => File.WriteAllBytes(Path.Combine(path, "input.video"), video));
            PipelineReply result = new(false);
            for (int i = 0; i < stages.Length; i++)
            {
                string folder = Local($"weights-stage-{i}");
                await hub.MaterializeAsync(bundle, new(stages[i].First, stages[i].Count), new(), folder, default);
                result = chain.Run(i, folder, false, default);
            }
            if (branches == 1) return result;
            if (chain.Branches != branches) throw new InvalidDataException("Video groups were not split.");
            string work = Local($"stage-{stages.Length - 1}-0");
            var layout = MediaLayout.ForGated(model, limits.VideoFramesPerPrompt);
            layout.Validate(bundle.Decoder!.Config.Shape);
            long bytes = 0;
            for (int i = 0; i < branches; i++)
            {
                var file = new FileInfo(Path.Combine(work, $"input.{i}.activation"));
                bytes += file.Length;
                file.CopyTo(Path.Combine(work, MediaInput.FileName(0, i)));
            }
            long reservation = model.TransferBytes(model.Embedding - 1, 0, limits.VideoFramesPerPrompt) + 9L * (branches - 1);
            var definition = new StageDefinition(bundle.Decoder.Config,
                new Workload(layout.Positions, 2, InferenceOnly: true) { LeaderMediaFileBytes = bytes }, new(0, 1));
            var descriptor = new MediaInput(layout, branches, bytes);
            MediaInput.Validate(definition, [descriptor]);
            using var index = new ProjectedMedia(work, 0, descriptor, layout.Positions);
            var spans = index.Index(default);
            if (bytes != reservation || spans.Length != 4 || spans[0].Tenths != 0 ||
                spans[1].Tenths != 5 || spans[2].Tenths != 11 || spans[3].Tenths != 16)
                throw new InvalidDataException("Video timestamp order or scheduled transfer changed.");
            return result;
        }
    }

    private static void CheckGrid()
    {
        using var scope = NewDisposeScope();
        var learned = tensor(new[] { 1f, 2f, 3f, 4f }).view(4, 1);
        var positions = AxialGrid.Positions(learned, 2, 1, 4);
        var q = zeros(1, 6, 1);
        var values = arange(6, dtype: ScalarType.Float32).view(1, 6, 1);
        var local = AxialGrid.Attention(q, q, values, 2, 3, 2, default);
        var global = AxialGrid.Attention(q, q, values, 2, 3, 0, default);
        if (!allclose(positions.view(-1), tensor(new[] { 1.5f, 2.25f, 2.75f, 2.25f })) ||
            !allclose(local.view(-1), tensor(new[] { 2f, 2f, 3.5f, 2f, 2f, 3.5f })) ||
            !allclose(global, full_like(global, 2.5)) ||
            AxialTowerGeometry.Resize(224, 672, 28, 256, 4096) != (224, 672))
            throw new InvalidDataException("Unexpected axial interpolation or partial attention window.");
    }
}
