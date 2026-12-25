using System.Diagnostics;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Geometry;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

/// <summary>Optional local integration test with real sparse-structure weights and a deterministic input.
/// Only this subnetwork is run. No image, pretrained latent or network access is required.</summary>
internal sealed class LiToTrellisChecks(string directory, string checkpoint)
{
    private readonly LiToConfiguration _config = new();
    private readonly PipelineRuntimeLimits _limits = new() { MaxOutputMiB = 1024 };
    private readonly string _result = Path.Combine(directory, "result.bin");
    private readonly string _activation = Path.Combine(directory, "input.activation");

    private WeightSlice[] Inspect()
    {
        var index = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
        SafeTensorArchive.ReadShard(index, checkpoint, SafeTensorArchive.MaxHeaderBytes);
        return index.Values.Select(t => t with { Name = LiToConfiguration.Volume + t.Name }).ToArray();
    }

    internal void Block(int index, int tile)
    {
        var grid = _config.Grid(index);
        // A random hidden map can excite every voxel. This isolated volume test returns only
        // the occupancy indices and does not render a file for those artificial cells.
        int fullGrid = checked((int)(_config.OutputBytes(int.MaxValue) >> 20) + 1);
        var limits = _limits with { PrefillChunkTokens = tile, MaxOutputMiB = fullGrid };
        int first = _config.VoxelBlocks + index;
        var weights = Inspect().Where(t => _config.BlockOf(t.Name) == first).ToArray();
        Stage(weights);
        using var model = new ModelWeights(new SafeTensorArchive(directory), default);
        PipelineStage[] stages = [new(0, first, 0, 0), new(first, 1, 0, 0),
            new(first + 1, _config.BlockCount - first - 1, 0, 0)];
        using (var scope = NewDisposeScope())
        {
            using var seed = new Generator(79, CPU);
            int r = grid.InputSize;
            int channels = index == 0 ? _config.VoxelChannels : grid.InputChannels;
            var input = LiToChecks.Context(directory, model, limits, new(stages));
            using var frame = new ActivationStream(input, true);
            frame.Write(zeros([_config.NumLatent, _config.DimLatent]), randn([r, r, r, channels], generator: seed));
        }
        File.Move(_result, _activation);
        var context = LiToChecks.Context(directory, model, limits, new(stages, 1));
        long start = Stopwatch.GetTimestamp();
        var reply = new LiToDecoder(context, _config, 0).Run(null);
        double milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        using var stream = File.OpenRead(_result);
        if (reply.Format != "igpa" || stream.Length > _config.TransferBytes(first, limits.MaxOutputMiB))
            throw new InvalidDataException("Invalid volume transfer.");
        using var process = Process.GetCurrentProcess();
        long estimated = _config.WorkspaceBytes(first, limits.MaxOutputMiB, tile);
        Console.WriteLine($"Volume {index}, tile {tile}, one CPU thread, {milliseconds:F1} ms, " +
            $"process peak {process.PeakWorkingSet64 / 1048576d:F1} MiB, " +
            $"planned workspace excluding weights and runtime {estimated / 1048576d:F1} MiB.");
        Console.WriteLine($"{stream.Length} bytes, IGPA SHA-256 {Convert.ToHexStringLower(SHA256.HashData(stream))}");
    }

    internal void Run()
    {
        var weights = Inspect();
        using var scope = NewDisposeScope();
        using var seed = new Generator(79, CPU);
        var tokens = zeros([_config.NumLatent, _config.DimLatent]);
        int r = _config.Resolution;
        // Excite only the central cube so the fixture includes both empty and occupied cells.
        var grid = randn([r, r, r, _config.VoxelChannels], generator: seed);
        grid.narrow(0, r / 4, r / 2).narrow(1, r / 4, r / 2).narrow(2, r / 4, r / 2).mul_(4);
        var full = Evaluate(weights, tokens, grid, _config.VolumeBlocks);
        var split = Evaluate(weights, tokens, grid, 1);
        if (!full.AsSpan().SequenceEqual(split)) throw new InvalidDataException("Sliced sparse occupancy differs.");

        File.Move(_result, _activation, true);
        using var model = new ModelWeights(new SafeTensorArchive(directory), CancellationToken.None);
        PipelineStage[] stages = [new(0, _config.PointStart, 0, 0), new(_config.PointStart, _config.PointBlocks + 1, 0, 0)];
        var reader = LiToChecks.Context(directory, model, _limits, new(stages, 1));
        using var stream = new ActivationStream(reader, false);
        var frame = stream.Read(2);
        stream.ExpectEnd();
        var ids = frame[1];
        if (!frame[0].bytes.SequenceEqual(tokens.bytes) || ids.dtype != ScalarType.Int32 || ids.min().item<int>() < 0 ||
            ids.max().item<int>() >= _config.GridCells)
            throw new InvalidDataException($"Unexpected sparse structure output {ids.numel()} cells, first {ids.min().item<int>()}.");
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"PASS {weights.Length} tensors, {ids.numel()} occupied cells, identical IGPA, " +
            $"process peak {process.PeakWorkingSet64 / 1048576d:N1} MiB.");
    }

    private byte[] Evaluate(WeightSlice[] weights, Tensor tokens, Tensor grid, int count)
    {
        var stages = new List<PipelineStage> { new(0, _config.VoxelBlocks, 0, 0) };
        for (int i = _config.VoxelBlocks; i < _config.PointStart; i += count)
            stages.Add(new(i, Math.Min(_config.PointStart - i, count), 0, 0));
        stages.Add(new(_config.PointStart, _config.PointBlocks + 1, 0, 0));
        var layout = stages.ToArray();
        long downloaded = 0, transferred = 0;
        var elapsed = TimeSpan.Zero;
        File.Delete(_result);
        for (int i = 1; i < layout.Length - 1; ++i)
        {
            using var batch = NewDisposeScope();
            int start = layout[i].First, end = layout[i + 1].First;
            var assigned = weights.Where(t =>
            {
                int block = _config.BlockOf(t.Name);
                return block >= start && block < end;
            }).ToArray();
            Stage(assigned);
            var archive = new SafeTensorArchive(directory);
            long bytes = archive.Tensors.Sum(t => t.Length);
            downloaded += bytes;
            using var model = new ModelWeights(archive, CancellationToken.None);
            if (i == 1)
            {
                var input = LiToChecks.Context(directory, model, _limits, new(layout));
                using var frame = new ActivationStream(input, true);
                frame.Write(tokens, grid);
            }
            File.Move(_result, _activation, true);
            var budget = count == 1 ? _limits with { PrefillChunkTokens = 16 } : _limits;
            var context = LiToChecks.Context(directory, model, budget, new(layout, i));
            var watch = Stopwatch.StartNew();
            var reply = new LiToDecoder(context, _config, 0).Run(null);
            watch.Stop();
            elapsed += watch.Elapsed;
            long output = new FileInfo(_result).Length;
            if (reply.Format != "igpa" || output > _config.TransferBytes(end - 1, _limits.MaxOutputMiB))
                throw new InvalidDataException("Invalid volume transfer.");
            transferred += output;
            Console.WriteLine($"[{start}..{end}) {bytes} B weights, {output} B out, {watch.Elapsed.TotalMilliseconds:N1} ms");
        }
        if (downloaded != weights.Sum(t => t.Length)) throw new InvalidDataException("Repeated or missing weights.");
        Console.WriteLine($"{layout.Length - 2} stage(s), {downloaded} B weights, {transferred} B out, {elapsed.TotalSeconds:N3} s");
        return File.ReadAllBytes(_result);
    }

    private void Stage(WeightSlice[] selected)
    {
        using var input = File.OpenRead(checkpoint);
        using var file = File.Create(Path.Combine(directory, "model.safetensors"));
        file.Write(HubClient.CompactHeader(selected));
        var buffer = new byte[65536];
        foreach (var t in selected)
        {
            input.Position = t.Offset;
            long remaining = t.Length;
            while (remaining > 0)
            {
                int count = (int)Math.Min(buffer.Length, remaining);
                input.ReadExactly(buffer.AsSpan(0, count));
                file.Write(buffer, 0, count);
                remaining -= count;
            }
        }
    }
}
