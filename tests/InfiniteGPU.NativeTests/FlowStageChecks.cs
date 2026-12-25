using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Geometry;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

/// <summary>Exercise an isolated flow block with a compact, already bound set of weights.
/// Run each streaming threshold in a separate process to compare peak memory.</summary>
internal static class FlowStageChecks
{
    private const long MiB = 1L << 20;

    internal static void Run(string source, int block, int tile, long minimum, string settings, string? reference)
    {
        if (minimum < 0 || tile <= 0) throw new ArgumentOutOfRangeException();
        using var root = JsonDocument.Parse(File.ReadAllBytes(settings),
            new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var options = root.RootElement.GetProperty("TaskLimits").GetProperty("Pipelines");
        long runtime = options.GetProperty("RuntimeMiB").GetInt64() * MiB;
        int margin = options.GetProperty("AllocationMarginPercent").GetInt32();
        var config = JsonSerializer.Deserialize<FlowConfiguration>(File.ReadAllBytes(Path.Combine(source, "flow.json")))
            ?? throw new InvalidDataException("A bound flow configuration is required.");
        config.Validate();
        var archive = new SafeTensorArchive(source);
        if (block < 0 || block >= config.NumSharedBlocks || archive.Tensors.Any(t => config.BlockOf(t.Name) != block))
            throw new InvalidDataException("A foreign tensor entered the stage.");
        long initial = Tensor.TotalCount;
        var work = Directory.CreateTempSubdirectory("InfiniteGPU-FlowEntry-");
        try
        {
            set_num_threads(1);
            using var guard = inference_mode();
            using var weights = new ModelWeights(archive, default, streamFromBytes: minimum);
            var limits = new PipelineRuntimeLimits { DiffusionSeed = 1234567, PrefillChunkTokens = tile };
            PipelineStage[] stages = [new(0, block + 1, 0, 0), new(block + 1, 1, 0, 0),
                new(block + 2, config.BlockCount - 1 - block, 0, 0)];
            var prior = LiToChecks.Context(work.FullName, weights, limits, new(stages));
            using (var scope = NewDisposeScope())
            {
                using var generator = new Generator(129, CPU);
                using var frame = new ActivationStream(prior, true);
                if (block == 0) frame.Write(randn([1, config.ConditionTokens, config.DimCondition], generator: generator));
                else frame.Write(randn([1, config.Tokens, config.HiddenSize], generator: generator), tensor(1234567L));
            }
            var context = LiToChecks.Context(work.FullName, weights, limits, new(stages, 1));
            File.Move(prior.OutputPath, context.InputPath);
            long start = Stopwatch.GetTimestamp();
            new FlowGenerator(context, config).Run(1, null);
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            using var stream = File.OpenRead(context.OutputPath);
            if (stream.Length != config.TransferBytes(block)) throw new InvalidDataException("Unexpected flow frame.");
            long resident = 0, scratch = 0;
            foreach (var t in archive.Tensors)
            {
                long bytes = ProjectionTiles.ResidentBytes(t);
                if (minimum > 0 && bytes >= minimum)
                    scratch = Math.Max(scratch, Math.Min(bytes, Math.Max(PipelinePlanner.ConversionBufferBytes,
                        t.Dimensions[1] * sizeof(float))));
                else resident += t.Dimensions.Aggregate((long)sizeof(float), (n, d) => checked(n * d));
            }
            long estimate = runtime + config.WorkspaceBytes(block, tile) + (resident + scratch) * (100 + margin) / 100;
            using var process = Process.GetCurrentProcess();
            Console.WriteLine($"{archive.Tensors.Count} tensors, tile {tile}, stream threshold {minimum}, one thread, " +
                $"{elapsed:F1} ms, resident {resident / (double)MiB:F1} MiB, peak working set " +
                $"{process.PeakWorkingSet64 / (double)MiB:F1} MiB, budget {estimate / (double)MiB:F1} MiB.");
            if (process.PeakWorkingSet64 > estimate) throw new InvalidDataException("The flow block exceeded its budget.");
            Console.WriteLine($"{stream.Length} bytes, IGPA SHA-256 {Convert.ToHexStringLower(SHA256.HashData(stream))}");
            if (reference is not null)
            {
                if (!File.Exists(reference)) File.Copy(context.OutputPath, reference);
                else Compare(LiToChecks.Context(work.FullName, weights, limits, new(stages, 2)), reference);
            }
        }
        finally { work.Delete(true); }
        if (Tensor.TotalCount != initial) throw new InvalidDataException("Flow block retained tensors.");
    }

    private static void Compare(StageContext stage, string reference)
    {
        using var scope = NewDisposeScope();
        Tensor Read(string file)
        {
            File.Copy(file, stage.InputPath, true);
            using var input = new ActivationStream(stage, false);
            var values = input.Read(2);
            input.ExpectEnd();
            if (values[1].item<long>() != 1234567L) throw new InvalidDataException("Flow seed changed.");
            return values[0];
        }
        var expected = Read(reference);
        var actual = Read(stage.OutputPath);
        if (!expected.shape.SequenceEqual(actual.shape)) throw new InvalidDataException("Activation shape changed.");
        var x = MemoryMarshal.Cast<byte, float>(expected.bytes);
        var y = MemoryMarshal.Cast<byte, float>(actual.bytes);
        float error = 0, worst = 0;
        int outside = 0;
        double squared = 0;
        for (int i = 0; i < x.Length; ++i)
        {
            float delta = Math.Abs(x[i] - y[i]);
            if (delta > error) (error, worst) = (delta, x[i]);
            // Retain the absolute bound near zero. Large projection magnitudes can be
            // hundreds, where two representable FP32 steps already exceed 0.0001.
            if (delta > 1e-4f)
            {
                float magnitude = Math.Abs(x[i]);
                float unit = magnitude - MathF.BitDecrement(magnitude);
                if (delta > 2 * unit) ++outside;
            }
            squared += (double)delta * delta;
        }
        Console.WriteLine($"Activation difference, max {error:G5} at value {worst:G9}, RMS {Math.Sqrt(squared / x.Length):G5}.");
        if (!float.IsFinite(error) || outside != 0)
            throw new InvalidDataException($"{outside} flow activations exceeded the precision bound.");
    }
}
