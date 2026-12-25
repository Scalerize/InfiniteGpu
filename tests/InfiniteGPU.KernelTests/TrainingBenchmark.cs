using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.KernelTests;

/// <summary>Compare identical LoRA updates with and without adaptive dense products and fusion.</summary>
internal static class TrainingBenchmark
{
    private sealed record Observation(StepReport Step, double Milliseconds, float[] Weights);
    private sealed record FusionDecision(bool Decided, bool Selected);

    internal static async Task RunAsync(string directory, int rows, int layers, int stages, int steps, int bytes,
        bool reverse, CancellationToken ct, bool stream = false, bool force = false)
    {
        var mode = stream ? ProjectionMode.Tiled : ProjectionMode.Resident;
        var archive = new SafeTensorArchive(directory);
        var config = DecoderConfig.Read(directory, archive: archive);
        if (layers > config.NumHiddenLayers || stages > layers || stages < 1 || steps < (stream ? 1 : 3))
            throw new ArgumentOutOfRangeException(nameof(layers));
        config = config with { NumHiddenLayers = layers };
        var shape = config.Shape;
        int[] sequence;
        if (stream) sequence = Enumerable.Range(1, rows + 1).Select(i => i % config.VocabSize).ToArray();
        else
        {
            using var tokenizer = new DecoderTokenizer(directory);
            var text = tokenizer.Encode("In winter, water freezes at zero degrees Celsius. The capital of France is Paris. ");
            sequence = Enumerable.Range(0, rows + 1).Select(i => text[i % text.Length]).ToArray();
        }
        long workspace = bytes == 4 && !stream ? MatrixShape.DecoderBytes(shape, rows, 128L << 20, training: true) : 0;
        var work = new Workload(rows, rows, AdapterRank: 4, WeightBytes: bytes,
            ReturnToEmbedding: shape.Tied, SourceWeightBytes: config.SourceWeightBytes) { StreamWeights = stream };
        var firstRun = await TrainAsync(reverse);
        var secondRun = await TrainAsync(!reverse);
        var (baseline, optimized) = reverse ? (secondRun, firstRun) : (firstRun, secondRun);
        double loss = 0, gradient = 0, weights = 0;
        for (int step = 0; step < steps; step++)
        {
            var a = baseline[step];
            var b = optimized[step];
            loss = Math.Max(loss, Math.Abs(a.Step.Loss - b.Step.Loss));
            gradient = Math.Max(gradient, Math.Abs(b.Step.GradientNorm / a.Step.GradientNorm - 1));
            if (a.Weights.Length != b.Weights.Length) throw new InvalidDataException("Missing trained parameters.");
            for (int i = 0; i < a.Weights.Length; i++)
                weights = Math.Max(weights, Math.Abs(a.Weights[i] - b.Weights[i]));
        }

        static double Median(Observation[] samples)
        {
            double[] times = samples.Skip(samples.Length / 2).Select(s => s.Milliseconds).Order().ToArray();
            return (times[(times.Length - 1) / 2] + times[times.Length / 2]) / 2;
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            rows, layers, stages, steps, bytes, reverse, stream, force, workspace, loss, gradient, weights,
            initialLoss = optimized[0].Step.Loss, finalLoss = optimized[^1].Step.Loss,
            baselineMs = Median(baseline), adaptiveMs = Median(optimized),
            baselineTotalMs = baseline.Sum(s => s.Milliseconds), adaptiveTotalMs = optimized.Sum(s => s.Milliseconds)
        }));
        if (!double.IsFinite(loss + gradient + weights) || loss > 1e-4 || gradient > 2e-4 || weights > 2e-5 ||
            bytes == 2 && loss + gradient + weights != 0)
            throw new ArithmeticException("The optimized trajectory diverged from native training.");
        return;

        async Task<Observation[]> TrainAsync(bool optimize)
        {
            var job = work with { MatrixWorkspaceBytes = optimize ? workspace : 0 };
            var local = new DecoderStage[stages];
            for (int i = 0; i < stages; i++)
            {
                int first = i * layers / stages, end = (i + 1) * layers / stages;
                var definition = new StageDefinition(config, job, new LayerRange(first, end - first));
                local[i] = new DecoderStage(definition, archive, 1L << 30, ct: ct);
                if (optimize && !force) continue;
                foreach (var group in new[] { local[i].AttentionFusion, local[i].FeedForwardFusion })
                {
                    Set(group.ForRows(rows, mode));
                    Set(group.ForGradient(rows, mode).Choice);
                }

                void Set(KernelChoice choice)
                {
                    if (!optimize) choice.Reject();
                    else while (!choice.Decided) choice.Register(choice.AlternativeAt(0) ? 1 : 100);
                }
            }
            await using var pipeline = new DecoderPipeline(local);
            if (rows > 1 && !stream)
            {
                // Warm the runtime on a different geometry without seeding the measured profile.
                var initial = await pipeline.SnapshotAsync(ct);
                await pipeline.TrainStepAsync(sequence[..2], .02, 1, ct);
                await pipeline.RestoreAsync(initial, ct);
            }
            var results = new Observation[steps];
            for (int step = 0; step < steps; step++)
            {
                var start = Stopwatch.GetTimestamp();
                var report = await pipeline.TrainStepAsync(sequence, .02, 1, ct);
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (report.Version != step + 1 || report.Examples != rows || report.GradientNorm <= 0 ||
                    !double.IsFinite(report.Loss + report.GradientNorm))
                    throw new ArithmeticException("Invalid update.");
                var parameters = (await pipeline.SnapshotAsync(ct)).Stages.SelectMany(Parameters).ToArray();
                results[step] = new(report, elapsed, parameters);
            }
            if (optimize)
                foreach (var stage in local)
                {
                    FusionDecision Profile(FusionPolicy policy)
                    {
                        var trial = policy.ForGradient(rows, mode).Choice;
                        return new(trial.Decided, trial.Selected);
                    }
                    var engine = stage.Matrix;
                    if (engine?.MaximumBytes > workspace) throw new InvalidOperationException("Workspace exceeded.");
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        stage.Definition.Layers, attention = Profile(stage.AttentionFusion),
                        feedForward = Profile(stage.FeedForwardFusion), engine?.Trials, engine?.GradientTrials,
                        engine?.SelectedCount, engine?.FastCalls, engine?.MaximumBytes, engine?.LargestError,
                        times = results.Select(r => r.Milliseconds)
                    }));
                }
            return results;
        }
    }

    private static float[] Parameters(byte[] data)
    {
        int start = checked(8 + (int)BinaryPrimitives.ReadInt64LittleEndian(data));
        return MemoryMarshal.Cast<byte, float>(data.AsSpan(start)).ToArray();
    }
}
