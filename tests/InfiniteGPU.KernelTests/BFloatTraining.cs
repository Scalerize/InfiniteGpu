using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

namespace InfiniteGPU.KernelTests;

/// <summary>Exercise the complete 30-layer model on five supervised tokens with rank-four adapters.</summary>
internal static class BFloatTraining
{
    private const int Steps = 4;
    private const int Budget = 1024 * 1024 * 1024;

    private sealed record Observation(StepReport Step, double Milliseconds, float[] Weights);
    private sealed record Trajectory(float[] Initial, List<Observation> Steps, PredictedToken Before, PredictedToken After);

    public static async Task RunAsync(string directory, CancellationToken ct)
    {
        if (get_num_threads() != 1) throw new InvalidOperationException("Run the CPU test on one thread.");
        var config = DecoderConfig.Read(directory);
        if (config.Shape is not { Heads: 9, KeyValueHeads: 3, HeadWidth: 64, Vocabulary: 49152, Layers: 30, Tied: true })
            throw new InvalidDataException("This benchmark requires the SmolLM2 135M weights.");
        using var tokenizer = new DecoderTokenizer(directory);
        int[] sequence = tokenizer.Encode("Water freezes at zero degrees Celsius");
        if (sequence.Length != 6) throw new InvalidDataException("Unexpected tokenization.");
        await using var weightsFile = File.OpenRead(Path.Combine(directory, "model.safetensors"));
        string hash = Convert.ToHexString(await SHA256.HashDataAsync(weightsFile, ct));
        if (hash != "80521B40281D6CE74E35C9282C22539E75AA0AC8578892B2A59955EF78D55DA1")
            throw new InvalidDataException("Unexpected source weights.");
        var source = new SafeTensorArchive(directory);
        var job = new Workload(16, 16, AdapterRank: 4, WeightBytes: 2, SourceWeightBytes: 2);
        var definition = new StageDefinition(config, job, new LayerRange(0, 30));
        var probe = new NativeDerivative();
        using (var test = zeros(512, 512, dtype: ScalarType.BFloat16))
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                sequence, hash, blocked = FrozenLinear.UseBlockedGradient(test), layers = 30, rank = 4,
                learningRate = .05, clip = 1, steps = Steps
            }));
        var baseline = await TrainAsync(probe);
        var current = await TrainAsync(null);
        if (probe.Derivatives == 0 || !baseline.Initial.SequenceEqual(current.Initial) ||
            baseline.Before != current.Before || baseline.After.Id != current.After.Id ||
            current.Before.Id != sequence[^1] || current.Steps[^1].Step.Loss >= current.Steps[0].Step.Loss)
            throw new ArithmeticException("Unexpected prediction, initialization or learning trajectory.");
        for (int i = 0; i < Steps; i++)
            CompareUpdates(i, baseline, current);
        return;

        async Task<Trajectory> TrainAsync(IFrozenLinearDevice? device)
        {
            await using var pipeline = new DecoderPipeline([
                new DecoderStage(definition, source, Budget, ct: ct, deviceExtension: device)]);
            long idle = Tensor.TotalCount;
            var initial = Parameters(await pipeline.SnapshotAsync(ct));
            var before = await PredictAsync();
            var updates = new List<Observation>();
            for (int index = 1; index <= Steps; index++)
            {
                long time = Stopwatch.GetTimestamp();
                var report = await pipeline.TrainStepAsync(sequence, .05, 1, ct);
                double elapsed = Stopwatch.GetElapsedTime(time).TotalMilliseconds;
                if (report.Version != index || report.Examples != 5 || !double.IsFinite(report.Loss) ||
                    !(report.GradientNorm > 0) || !double.IsFinite(report.GradientNorm) || Tensor.TotalCount != idle)
                    throw new InvalidOperationException("Invalid update or retained tensor.");
                updates.Add(new Observation(report, elapsed, Parameters(await pipeline.SnapshotAsync(ct))));
                Console.WriteLine(JsonSerializer.Serialize(new { optimized = device is null, report, elapsed }));
            }
            var after = await PredictAsync();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                optimized = device is null, before, after, parameters = initial.Length,
                nativeDerivatives = device is null ? 0 : probe.Derivatives
            }));
            return new Trajectory(initial, updates, before, after);

            async Task<PredictedToken> PredictAsync()
            {
                await foreach (var token in pipeline.GenerateAsync(sequence[..^1], 1, ct)) return token;
                throw new InvalidOperationException("No prediction for a non-empty prompt.");
            }
        }
    }

    private static void CompareUpdates(int index, Trajectory baseline, Trajectory current)
    {
        var native = baseline.Steps[index];
        var updated = current.Steps[index];
        double difference = 0, magnitude = 0, worst = 0;
        for (int i = 0; i < baseline.Initial.Length; i++)
        {
            double gap = native.Weights[i] - updated.Weights[i];
            double reference = native.Weights[i] - baseline.Initial[i];
            difference += gap * gap;
            magnitude += reference * reference;
            worst = Math.Max(worst, Math.Abs(gap));
        }
        double relative = Math.Sqrt(difference / magnitude);
        double loss = Math.Abs(native.Step.Loss - updated.Step.Loss);
        double norm = Math.Abs(native.Step.GradientNorm - updated.Step.GradientNorm) / native.Step.GradientNorm;
        Console.WriteLine(JsonSerializer.Serialize(new { version = index + 1, relative, worst, loss, norm }));
        if (relative != 0 || norm != 0 || loss != 0 ||
            !MemoryMarshal.AsBytes<float>(native.Weights).SequenceEqual(MemoryMarshal.AsBytes<float>(updated.Weights)))
            throw new ArithmeticException("The update diverged from the native BF16 trajectory.");
    }

    private static float[] Parameters(AdapterSnapshot snapshot)
    {
        var data = snapshot.Stages.Single();
        int offset = checked(8 + (int)BinaryPrimitives.ReadInt64LittleEndian(data));
        return MemoryMarshal.Cast<byte, float>(data.AsSpan(offset)).ToArray();
    }

    // Use the ordinary BF16 matmul for every frozen input gradient, regardless of ISA detection.
    private sealed class NativeDerivative : IFrozenLinearDevice
    {
        public int Derivatives { get; private set; }

        public bool TryForward(Tensor input, Tensor weight, out Tensor output)
        {
            output = null!;
            return false;
        }

        public bool TryBackward(Tensor gradient, Tensor weight, out Tensor output)
        {
            Derivatives++;
            output = gradient.mm(weight);
            return true;
        }
    }
}
