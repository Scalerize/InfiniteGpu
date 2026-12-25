using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;

internal static partial class VocoderPartitionChecks
{
    private static void Boundaries(VocoderBand[] bands)
    {
        foreach (var level in bands)
        foreach (int tile in new[] { 1, 7, 23, 1000 })
        foreach (int frames in new[] { 1, 2, 7, 55, 121 })
        {
            long length = 0;
            for (int first = 0; first < frames; first += tile)
            {
                int count = Math.Min(frames - first, tile);
                long rows = (long)count * level.Scale + Math.Min(level.Margin, first * level.Scale) +
                    Math.Min(level.Margin, (frames - first - count) * level.Scale);
                length += 44 + rows * level.Channels * sizeof(float);
            }
            if (level.TransferBytes(frames, tile) != length ||
                level.MaximumTransfer(frames, tile, long.MaxValue) < length + 9 ||
                level.MaximumTransfer(frames, tile, 1) != level.TransferBytes(1, tile) + 9)
                throw new InvalidDataException("Incorrect clipped transfer.");
        }
    }

    private static void Layout(string path)
    {
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(path, "config.json")));
        var original = new SafeTensorArchive(path);
        var spec = TensorSchema.Bind(config.RootElement, original.Tensors);
        var network = spec.Network;
        var settings = Configuration.Read<VitsConfiguration>(path);
        var bands = settings.Geometry().Bands!;
        int duration = network.Layers + 1;
        if (network.Vocoder.Bands is not { } expected || !bands.SequenceEqual(expected) ||
            network.Blocks != duration + bands.Length) throw new InvalidDataException("Incomplete vocoder layout.");
        Boundaries(bands);
        int start = network.Layers + network.Flows + 2;
        for (int i = 0; i < settings.UpsampleRates.Length; i++)
        {
            int block = start + i + 1;
            if (network.BlockFor($"decoder.upsampler.{i}.weight") != block ||
                network.BlockFor($"decoder.resblocks.{i * network.Vocoder.Residuals}.convs1.0.weight") != block)
                throw new InvalidDataException("Upsampling and residual weights were separated.");
        }
        var layout = network.Measure(original.Tensors, 1024);
        var generation = new GenerationBudget(1, 0, 384);
        long[] Workspace(int tile) => PipelinePlanner.EstimateWorkspace(layout, 1, 192, tile, 0);
        const long runtime = 128L << 20;
        var minimum = Workspace(1);
        long single = runtime + layout.MetadataBytes + layout.Shared.Resident;
        long local = single + layout.Blocks[duration..].Sum(x => x.Resident) + minimum[duration..].Max();
        long cut = single + layout.Blocks.Select((x, i) => x.Resident + minimum[i]).Max();
        if (local <= cut) throw new InvalidDataException("This fixture cannot distinguish local and split bands.");
        var limited = Place((local + cut) / 2);
        var full = Place(local + (256L << 20));
        if (limited.Stages[^1].Stage.Range.Start <= duration || full.Stages[^1].Stage.Range.Start > duration)
            throw new InvalidDataException("Unnecessary or missing vocoder transfer.");
        Console.WriteLine($"PASS local {full.Stages.Length} stages, tile={full.PrefillChunkTokens}, " +
            $"limited {limited.Stages.Length} stages, tile={limited.PrefillChunkTokens}, " +
            $"boundaries={string.Join(",", limited.Stages.Select(p => p.Stage.Range.End))}.");
        return;

        TiledPlan Place(long capacity)
        {
            PipelineDevice[] pcs = [new(Guid.NewGuid(), capacity, 1L << 34, 15, 100, 4, true)];
            var planner = new DevicePlanner(layout, runtime, Workspace(generation.PrefillChunkTokens), pcs, 0, 0);
            var choice = planner.PlanVocoder(0, 0, network.Blocks, generation, Workspace);
            int next = 0;
            foreach (var device in choice.Stages)
            {
                if (device.Stage.Range.Start != next || device.Stage.MemoryBytes > capacity)
                    throw new InvalidDataException("Invalid placement.");
                next = device.Stage.Range.End;
            }
            if (next != network.Blocks) throw new InvalidDataException("Missing vocoder operations.");
            return choice;
        }
    }
}
