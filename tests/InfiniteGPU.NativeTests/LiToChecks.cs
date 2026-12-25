using System.Runtime.InteropServices;
using System.Text;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Geometry;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static class LiToChecks
{
    internal static void Run(string[] args)
    {
        if (args is ["reference", var source, var number, var target])
        {
            LiToCalibration.Record(source, int.Parse(number), target);
            return;
        }
        if (args is ["replay", var directory, var stage, .. var compare])
        {
            LiToReplay.Run(directory, int.Parse(stage), compare.SingleOrDefault() is { } count ? int.Parse(count) : null);
            return;
        }
        bool volume = args is ["trellis", _] or ["trellis", _, _, _];
        if (args.Length != 0 && !volume)
            throw new ArgumentException("Expected lito-checks [trellis checkpoint [block tile] | " +
                "replay capture stage [comparisonBlocks] | reference capture stage destination].");
        set_num_threads(volume && args.Length == 2 ? 2 : 1);
        using var inference = inference_mode();
        long baseline = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-LiTo-");
        try
        {
            if (!volume) Compare(root.FullName);
            else
            {
                var test = new LiToTrellisChecks(root.FullName, args[1]);
                if (args is [_, _, var block, var tile]) test.Block(int.Parse(block), int.Parse(tile));
                else test.Run();
            }
        }
        finally { root.Delete(true); }
        Require(Tensor.TotalCount == baseline, "Decoder retained tensors.");
    }

    private static void Compare(string path)
    {
        using var scope = NewDisposeScope();
        var fixture = new LiToFixture();
        var config = LiToConfiguration.FromWeights(fixture.Weights, LiToFixture.Tokens) with { WindowSize = .75f };
        var limits = new PipelineRuntimeLimits { MaxOutputMiB = 1 };
        Require(config.BlockCount == 9 && config.PointStart == 6, "Unexpected test topology.");
        Require(config.BlockOf("pretrained_tokenizer.mesh_decoder.grid") == -1, "Foreign head selected.");
        Reject(() => LiToConfiguration.FromWeights(fixture.Weights.Skip(1), config.NumLatent));
        Reject(() => LiToConfiguration.FromWeights(fixture.Weights.Append(fixture.Weights[0]), config.NumLatent));
        Require(config.VoxelMlpWidth == config.VoxelWidth * 2 && config.PointMlpWidth == config.PointWidth &&
            config.HeadMlpWidth == config.PointWidth, "Feed-forward workspace was not bound to the weights.");
        Reject(() => (config with { VoxelHeads = 0 }).Validate());
        var large = new LiToConfiguration();
        Require(large.OutputBytes(1024) <= 1024L << 20 &&
            large.OutputBytes(1024) + large.VertexBytes * large.Expansion > 1024L << 20, "Inexact file budget.");
        Require(large.TransferBytes(large.PointStart, 256) < large.TransferBytes(large.PointStart, 1024),
            "Projection was not adapted to the requested geometry budget.");

        Require(large.WorkspaceBytes(0, 1024, 16) < large.WorkspaceBytes(0, 1024, 256) &&
            large.WorkspaceBytes(large.PointStart - 1, 1024, 16) < large.WorkspaceBytes(large.PointStart - 1, 1024, 256) &&
            large.WorkspaceBytes(large.PointStart, 1024, 16) < large.WorkspaceBytes(large.PointStart, 1024, 256),
            "Prefill tiling did not affect peak memory.");
        using var random = new Generator(12345, CPU);
        var tokens = randn(1, config.NumLatent, config.DimLatent, generator: random);
        fixture.Write(path);
        string file = Path.Combine(path, "result.bin");
        byte[] full;
        using (var weights = new ModelWeights(new SafeTensorArchive(path), CancellationToken.None))
        {
            var stage = Context(path, weights, limits);
            var expected = new LiToReference(weights, config).Decode(tokens);
            var result = new LiToDecoder(stage, config, 0).Run(tokens);
            Require(result.Format == "ply" && expected.size(0) > 0, "Empty reference geometry.");
            full = File.ReadAllBytes(file);
            var header = Encoding.ASCII.GetBytes(config.VertexHeader((int)expected.size(0)));
            Require(full.AsSpan().StartsWith(header), "Wrong header or vertex count.");
            var values = MemoryMarshal.Cast<byte, float>(full.AsSpan(header.Length)).ToArray();
            var error = (tensor(values).view(expected.shape) - expected).abs().max().item<float>();
            Require(float.IsFinite(error) && error < 1e-4, $"Dense unpartitioned reference mismatch {error:E3}.");
            Console.WriteLine($"PASS dense reference, {expected.size(0)} vertices and maximum error {error:E3}.");
            File.Delete(file);
            new LiToDecoder(Context(path, weights, limits with { PrefillChunkTokens = 2 }), config, 0).Run(tokens);
            var tiled = File.ReadAllBytes(file);
            var fields = MemoryMarshal.Cast<byte, float>(tiled.AsSpan(header.Length)).ToArray();
            var tiledError = (tensor(fields).view(expected.shape) - expected).abs().max().item<float>();
            Require(tiled.AsSpan().StartsWith(header) && tiledError < 1e-4, "Small prefill tiles changed the geometry.");
            Console.WriteLine($"PASS two-row attention tiles, maximum error {tiledError:E3}.");
        }
        File.Delete(file);
        CompareTowers(path, fixture, config, limits, tokens, full);
        var stages = Enumerable.Range(0, config.BlockCount + 1).Select(i => new PipelineStage(i, 1, 0, 0)).ToArray();
        string incoming = Path.Combine(path, "input.activation");
        long transferred = 0, download = 0;
        for (int i = 0; i < config.BlockCount; ++i)
        {
            using var batch = NewDisposeScope();
            fixture.Write(path, config, i, i + 1);
            var archive = new SafeTensorArchive(path);
            Require(archive.Tensors.Count > 0 && archive.Tensors.All(t => config.BlockOf(t.Name) == i),
                "A stage downloaded foreign weights.");
            download += archive.Tensors.Sum(t => t.Length);
            using var weights = new ModelWeights(archive, CancellationToken.None);
            if (i == 0)
            {
                var prior = Context(path, weights, limits, new(stages));
                using (var frame = new ActivationStream(prior, true)) frame.Write(tokens);
                File.Move(file, incoming);
            }
            var stage = Context(path, weights, limits, new(stages, i + 1));
            var reply = new LiToDecoder(stage, config, 1).Run(null);
            if (i + 1 < config.BlockCount)
            {
                long bytes = new FileInfo(file).Length;
                Require(reply.Format == "igpa" && bytes <= config.TransferBytes(i, limits.MaxOutputMiB),
                    $"Invalid frame or underestimated transfer after {i}.");
                transferred += bytes;
                File.Move(file, incoming, true);
            }
            else Require(reply.Format == "ply" && File.ReadAllBytes(file).AsSpan().SequenceEqual(full),
                "Slicing changed a vertex.");
        }
        Require(download == fixture.Weights.Sum(t => t.Length), "Incomplete or repeated weights.");
        Console.WriteLine($"PASS {config.BlockCount} decoder blocks, {download} distinct bytes of weights, {transferred} frame bytes, identical PLY.");
        MalformedCells(path, config, stages, limits);
    }

    private static void CompareTowers(string path, LiToFixture fixture, LiToConfiguration config,
        PipelineRuntimeLimits limits, Tensor tokens, byte[] full)
    {
        int cut = config.VoxelBlocks;
        PipelineStage[] stages = [new(0, cut, 0, 0), new(cut, config.BlockCount - cut, 0, 0)];
        fixture.Write(path, config, 0, cut);
        using (var weights = new ModelWeights(new SafeTensorArchive(path), default))
        {
            var stage = Context(path, weights, limits, new(stages));
            var result = new LiToDecoder(stage, config, 0).Run(tokens);
            Require(result.Format == "igpa", "The voxel stage did not transfer a volume.");
            File.Move(stage.OutputPath, stage.InputPath);
        }
        fixture.Write(path, config, cut, config.BlockCount);
        using (var weights = new ModelWeights(new SafeTensorArchive(path), default))
        {
            var stage = Context(path, weights, limits, new(stages, 1));
            var result = new LiToDecoder(stage, config, 0).Run(null);
            Require(result.Format == "ply" && File.ReadAllBytes(stage.OutputPath).AsSpan().SequenceEqual(full),
                "Separately loaded volume and point weights changed the result.");
            File.Delete(stage.InputPath);
            File.Delete(stage.OutputPath);
        }
        Console.WriteLine("PASS sequential volume and point weight scopes, identical PLY.");
    }

    private static void MalformedCells(string path, LiToConfiguration config, PipelineStage[] stages,
        PipelineRuntimeLimits limits)
    {
        using var weights = new ModelWeights(new SafeTensorArchive(path), CancellationToken.None);
        var prior = Context(path, weights, limits, new(stages, config.BlockCount - 1));
        var last = Context(path, weights, limits, new(stages, config.BlockCount));
        void Send(int[] ids)
        {
            File.Delete(prior.OutputPath);
            using (var frame = new ActivationStream(prior, true))
                frame.Write(tensor(ids), zeros([ids.Length, config.PointWidth]));
            File.Move(prior.OutputPath, last.InputPath, true);
        }
        Send([0, 0]);
        Reject(() => new LiToDecoder(last, config, 1).Run(null));
        Send([config.GridCells]);
        Reject(() => new LiToDecoder(last, config, 1).Run(null));
        Send([-1]);
        new LiToDecoder(last, config, 1).Run(null);
        Require(File.ReadAllText(last.OutputPath) == config.VertexHeader(0), "Empty occupancy should not create invented vertices.");
    }

    internal static StageContext Context(string path, ModelWeights weights, PipelineRuntimeLimits limits,
        PipelinePartition? partition = null)
    {
        var job = new PipelineJob("test/geometry", "", "image-to-3d", 0, [], [], 1, PipelineBundle.Runtime, limits);
        return new(path, path, weights, new PipelineParameters(job, [], partition), limits, CancellationToken.None);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private static void Reject(Action test)
    {
        try { test(); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("Malformed decoder input was accepted.");
    }
}
