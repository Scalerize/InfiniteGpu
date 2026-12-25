using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

/// <summary>Compare full and streamed training, then move the same adapters to different layer owners.</summary>
internal static class AdapterLayoutChecks
{
    private static readonly int[][] Inputs = [[1, 2, 3, 4, 5], [6, 2, 4, 7, 9], [10, 4, 3, 12]];
    private const int Rank = 3;
    private const double Rate = .01;

    internal static async Task RunAsync(string? folder)
    {
        set_num_threads(1);
        long baseline = Tensor.TotalCount;
        var root = folder == null ? Directory.CreateTempSubdirectory("InfiniteGPU-Adapters-") : new DirectoryInfo(folder);
        if (folder != null && root.Exists) throw new IOException("Use a new fixture folder.");
        try
        {
            foreach (string kind in new[] { "hybrid", "packed", "untied", "gated", "gated-w4a4", "bf16" })
            {
                var directory = root.CreateSubdirectory(kind);
                if (kind is "gated" or "gated-w4a4")
                    MixedPrecisionChecks.WriteModel(directory, quantizeActivations: kind == "gated-w4a4");
                else HybridTextChecks.WriteFixture(directory.FullName, kind != "untied", kind == "packed",
                    bfloat16: kind == "bf16");
                await CheckAsync(directory, kind, folder != null);
            }
        }
        finally { if (folder == null) root.Delete(true); }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException($"Leaked {Tensor.TotalCount - baseline} tensors.");
    }

    internal static async Task CheckAsync(DirectoryInfo directory, string kind, bool save)
    {
        string path = directory.FullName;
        using var hub = new HubClient(new RepositoryFixture(path));
        var revision = await hub.ResolveAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default);
        var config = revision.Config;
        var shape = config.Shape;
        var archive = new SafeTensorArchive(path);
        if (kind == "gated-w4a4") CheckRoundedActivations(archive);
        string file = Path.Combine(path, "model.safetensors");
        var original = SHA256.HashData(File.ReadAllBytes(file));
        bool low = kind == "bf16";
        var work = new Workload(16, 12, 2, Rank, WeightBytes: low ? 2 : 4, ReturnToEmbedding: shape.Tied);
        LayerRange all = new(0, shape.Layers);
        var full = new StageDefinition(config, work, all);
        var packed = await Run([all], work, true);
        var replay = await Run([all], work with { CheckpointActivations = true, StreamWeights = true }, false);
        double replayError = Difference(packed.Snapshot.Stages.Single(), replay.Snapshot.Stages.Single());
        Require(replay.Report.Examples == packed.Report.Examples &&
            Math.Abs(replay.Report.Loss - packed.Report.Loss) < 1e-4 &&
            Math.Abs(replay.Report.GradientNorm - packed.Report.GradientNorm) < .0005 && replayError < 1e-5,
            $"Activation replay changed the packed {kind} update ({replayError:E3}).");
        int cut = shape.Layers / 2;
        LayerRange[] ranges = [new(0, cut), new(cut, shape.Layers - cut)];
        LayerRange[] distributed = shape.Layers > 2
            ? [new(0, 1), new(1, shape.Layers - 2), new(shape.Layers - 1, 1)] : ranges;
        var split = await Run(distributed, work with { ChunkTokens = 4, StreamWeights = true }, false);
        var merged = AdapterArchive.Select(full, split.Snapshot.Stages);
        double loss = Math.Abs(packed.Report.Loss - split.Report.Loss);
        double grad = Math.Abs(packed.Report.GradientNorm - split.Report.GradientNorm);
        double error = Difference(packed.Snapshot.Stages.Single(), merged);
        Require(loss < 1e-4 && grad < .0005 && error < 1e-5,
            $"Different gradients for {kind}: loss {loss:E3}, norm {grad:E3}, weights {error:E3}.");

        var inference = work with { InferenceOnly = true, StreamWeights = true, ChunkTokens = 2 };
        await using var reloaded = Create(ranges, inference);
        var bytes = ranges.Select(range =>
            AdapterArchive.Select(new(config, inference, range), split.Snapshot.Stages)).ToArray();
        await reloaded.RestoreAsync(new(split.Snapshot.Version, bytes));
        var after = await PredictAsync(reloaded);
        Require(after.Id == split.Token.Id && Math.Abs(after.Score - split.Token.Score) < (low ? .02 : .0001),
            "Repartition changed the restored model.");
        Require(original.SequenceEqual(SHA256.HashData(File.ReadAllBytes(file))), "Changed a frozen tensor file.");
        if (save)
        {
            var witness = new { Config = config, Workload = work, Inputs, packed.Report, packed.Token, Rate };
            File.WriteAllBytes(Path.Combine(path, "adapter.json"), JsonSerializer.SerializeToUtf8Bytes(witness));
            File.WriteAllBytes(Path.Combine(path, "adapter.bin"), packed.Snapshot.Stages.Single());
        }
        Console.WriteLine($"PASS {kind} 1/{distributed.Length} stages, packed/isolated, restore on 2, " +
            $"loss {packed.Report.Loss:F6}, norm {packed.Report.GradientNorm:F6}, " +
            $"Δloss {loss:E2}, Δnorm {grad:E2}, Δadapter {error:E2}, Δreplay {replayError:E2}");

        DecoderPipeline Create(LayerRange[] layers, Workload job)
        {
            var stages = new List<IDecoderStage>();
            foreach (var range in layers)
            {
                var definition = new StageDefinition(config, job, range);
                stages.Add(new DecoderStage(definition, archive, definition.PeakBytes));
            }
            return new(stages);
        }

        async Task<(StepReport Report, AdapterSnapshot Snapshot, PredictedToken Token)> Run(
            LayerRange[] ranges, Workload job, bool checkDerivative)
        {
            await using var pipeline = Create(ranges, job);
            var baseline = await pipeline.SnapshotAsync();
            for (int i = 0; i < ranges.Length; i++)
                CheckSnapshot(baseline.Stages[i], shape, ranges[i]);
            var first = await pipeline.TrainBatchAsync(Inputs, Rate, 1e6);
            Require(first.Examples == 11 && first.GradientNorm > 0 && first.Version == 1, "Invalid adapter step.");
            var step = await pipeline.SnapshotAsync();
            var second = await pipeline.TrainBatchAsync(Inputs, Rate, 1e6);
            var snapshot = await pipeline.SnapshotAsync();
            var token = await PredictAsync(pipeline);
            // Rounded activations use the straight-through estimator. Compare its backward to the
            // partition reference, and check the same tower with continuous activations by finite differences.
            if (checkDerivative && !low && kind != "gated-w4a4")
                await CheckDerivativeAsync(pipeline, baseline.Stages.Single(), step.Stages.Single(), first);
            return (second, snapshot, token);
        }
    }

    private static void CheckRoundedActivations(SafeTensorArchive archive)
    {
        var index = new BlockMatrixIndex(archive.Tensors);
        var descriptor = archive.Tensors.Select(t => index.For(t.Name)).First(m => m?.InputScale != null)!;
        using var rows = new BlockMatrixReader(descriptor);
        using var scope = NewDisposeScope();
        using var generator = new Generator(392, CPU);
        var dense = empty(rows.Rows, rows.Columns);
        rows.ReadRows(0, rows.Rows, MemoryMarshal.Cast<byte, float>(dense.bytes), default);
        var input = randn([4, rows.Columns], generator: generator).requires_grad_(true);
        var upstream = randn([4, rows.Rows], generator: generator);
        var matrix = new FrozenMatrix(rows, false, new FrozenMatrix.GradientStep());
        var output = matrix.Project(input, null, default, null, null);
        Require((output - input.matmul(dense.t())).abs().max().item<float>() > .001,
            "The activation scale was ignored.");
        output.backward([upstream]);
        using var gradient = input.grad ?? throw new InvalidDataException("Missing activation gradient.");
        Require((gradient - upstream.matmul(dense)).abs().max().item<float>() < 1e-6,
            "Expected the transpose of the decoded weight as straight-through derivative.");
    }

    private static async Task<PredictedToken> PredictAsync(DecoderPipeline pipeline)
    {
        await foreach (var token in pipeline.GenerateAsync([1, 6, 7, 8], 1)) return token;
        throw new InvalidDataException("Missing prediction after training.");
    }

    private static void CheckSnapshot(byte[] bytes, TransformerShape shape, LayerRange layers)
    {
        long elements = AdapterLayout.Elements(shape, layers, Rank);
        Require(Values(bytes).Length == elements, "Adapter payload size disagrees with placement.");
        using var header = JsonDocument.Parse(bytes.AsMemory(8, checked((int)BinaryPrimitives.ReadInt64LittleEndian(bytes))));
        Require(header.RootElement.EnumerateObject().Count() == 4 * layers.Count, "Wrong number of adapter tensors.");
        for (int i = layers.Start; i < layers.End; i++)
        {
            var targets = AdapterLayout.Layer(shape, i);
            foreach (var target in new[] { targets.First, targets.Second })
            {
                Check("lora_A.weight", Rank, target.Input);
                Check("lora_B.weight", target.Output, Rank);
                void Check(string name, int rows, int columns)
                {
                    var value = header.RootElement.GetProperty(target.CheckpointPrefix + name);
                    Require(value.GetProperty("dtype").GetString() == "F32" &&
                        value.GetProperty("shape").EnumerateArray().Select(d => d.GetInt32()).SequenceEqual([rows, columns]),
                        "Unexpected adapter name or shape.");
                }
            }
        }
    }

    // Central differences along the normalized update also check the head derivative and the final RMS norm.
    private static async Task CheckDerivativeAsync(DecoderPipeline pipeline, byte[] initial, byte[] updated, StepReport step)
    {
        const double epsilon = .001;
        double plus = await Loss(epsilon), minus = await Loss(-epsilon);
        double slope = (minus - plus) / (2 * epsilon);
        Require(Math.Abs(slope - step.GradientNorm) < .001 + .025 * step.GradientNorm,
            $"Finite-difference derivative {slope:E3} differs from {step.GradientNorm:E3}.");
        async Task<double> Loss(double distance)
        {
            var perturbed = initial.ToArray();
            Perturb(Values(perturbed), Values(updated), distance / (Rate * step.GradientNorm));
            await pipeline.RestoreAsync(new(0, [perturbed]));
            return (await pipeline.TrainBatchAsync(Inputs, Rate, 1e6)).Loss;
        }
    }

    private static void Perturb(Span<float> initial, ReadOnlySpan<float> updated, double scale)
    {
        for (int i = 0; i < initial.Length; i++) initial[i] += (float)((updated[i] - initial[i]) * scale);
    }

    internal static double Difference(byte[] first, byte[] second)
    {
        var a = Values(first);
        var b = Values(second);
        Require(a.Length == b.Length, "Wrong adapter parameter count.");
        double error = 0;
        for (int i = 0; i < a.Length; i++) error = Math.Max(error, Math.Abs(a[i] - b[i]));
        return error;
    }

    private static Span<float> Values(byte[] bytes) =>
        MemoryMarshal.Cast<byte, float>(bytes.AsSpan(checked((int)BinaryPrimitives.ReadInt64LittleEndian(bytes) + 8)));

    private static void Require(bool value, string error)
    {
        if (!value) throw new InvalidDataException(error);
    }
}
