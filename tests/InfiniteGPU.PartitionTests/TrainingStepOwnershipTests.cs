using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Training;
using InfiniteGPU.Testing;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.PartitionTests;

/// <summary>Two pure CPU graphs exchange the residual. Only the local SGD owner may publish state.</summary>
public sealed class TrainingStepOwnershipTests
{
    private const float Rate = 1f / 16, X = 2, Target = 5, Epsilon = 1f / 256;
    private const TrainingCapabilities Owner = TrainingCapabilities.WeightUpdate | TrainingCapabilities.Checkpoint;
    private static readonly TensorSpec Value = new(ScalarType.Float32, [1]);
    private static readonly byte[] Forward = RegionModel.Compile(new Region([Value, Value, Value, Value],
    [
        new(new TensorOperation(OperationKind.Mul), [0, 1]),
        new(new TensorOperation(OperationKind.Add), [4, 2]),
        new(new TensorOperation(OperationKind.Sub), [5, 3]),
        new(new TensorOperation(OperationKind.Mul), [6, 6])
    ], [6, 7], 1024) { Phase = RegionPhase.Forward }, default);
    private static readonly byte[] Backward = RegionModel.Compile(new Region([Value, Value, Value],
    [
        new(new TensorOperation(OperationKind.Add), [0, 0]),
        new(new TensorOperation(OperationKind.Mul), [3, 1]),
        new(new TensorOperation(OperationKind.Mul), [3, 2])
    ], [4, 5], 1024) { Phase = RegionPhase.Backward }, default);

    private static byte[] Checkpoint(float weight)
    {
        ReadOnlySpan<byte> header = """
            {"weight":{"dtype":"F32","shape":[1],"data_offsets":[0,4]},
             "bias":{"dtype":"F32","shape":[1],"data_offsets":[4,8]}}
            """u8;
        return [.. BitConverter.GetBytes((long)header.Length), .. header, .. BitConverter.GetBytes(weight),
            .. BitConverter.GetBytes(1f)];
    }

    private static string Digest(byte[] state) => Convert.ToHexString(SHA256.HashData(state));

    private static (float Residual, float Loss) Evaluate(float weight, float bias, float x)
    {
        var result = Inference.Run(Forward, [
            Graphs.Input<float>("t0", [weight], 1), Graphs.Input<float>("t1", [x], 1),
            Graphs.Input<float>("t2", [bias], 1), Graphs.Input<float>("t3", [Target], 1)]);
        return (result["t6"].AsTensor<float>().Single(), result["t7"].AsTensor<float>().Single());
    }

    private sealed record StepTrace(float Weight, float Bias, float Residual, float Loss, float WeightGradient,
        float InputGradient, double ForwardMs, double BackwardMs, double UpdateMs);

    private static byte[] Update(byte[] state, CancellationToken ct, Action<StepTrace>? record = null)
    {
        var weight = BitConverter.ToSingle(state.AsSpan()[^8..]);
        var bias = BitConverter.ToSingle(state.AsSpan()[^4..]);
        var start = Stopwatch.GetTimestamp();
        var (residual, loss) = Evaluate(weight, bias, X);
        double forward = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        start = Stopwatch.GetTimestamp();
        var result = Inference.Run(Backward, [
            Graphs.Input<float>("t0", [residual], 1), Graphs.Input<float>("t1", [X], 1),
            Graphs.Input<float>("t2", [weight], 1)]);
        float dw = result["t4"].AsTensor<float>().Single();
        float dx = result["t5"].AsTensor<float>().Single();
        double backward = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        // All values here are small dyadic fractions, so both central differences are exact in FP32.
        Assert.Equal((Evaluate(weight + Epsilon, bias, X).Loss - Evaluate(weight - Epsilon, bias, X).Loss)
            / (2 * Epsilon), dw);
        Assert.Equal((Evaluate(weight, bias, X + Epsilon).Loss - Evaluate(weight, bias, X - Epsilon).Loss)
            / (2 * Epsilon), dx);
        start = Stopwatch.GetTimestamp();
        var update = new SafeTensorSgd(state, Rate);
        update.Update("weight", [1], BitConverter.GetBytes(dw), ct);
        var checkpoint = update.Finish();
        record?.Invoke(new(weight, bias, residual, loss, dw, dx, forward, backward,
            Stopwatch.GetElapsedTime(start).TotalMilliseconds));
        return checkpoint;
    }

    [Fact]
    public async Task LostRepliesPreserveFrozenBiasAndOneVerifiedUpdatePerStep()
    {
        var run = new TrainingStepTransaction<byte[]>(6, Processor.Cpu, Owner);
        byte[] current = Checkpoint(0);
        float expectedWeight = 0, expectedLoss = 16;
        int updates = 0;
        string? directory = Environment.GetEnvironmentVariable("INFINITEGPU_REGION_METRICS");
        var traces = new List<object>();
        var io = directory == null ? null : ProcessIo.Capture();
        for (int step = 1; step <= 6; step++)
        {
            var input = current;
            StepTrace? trace = null;
            string digest = Digest(input);
            Task<byte[]> Stage(CancellationToken ct)
            {
                updates++;
                return Task.FromResult(Update(input, ct, measured => trace = measured));
            }
            current = await run.CommitAsync(step, digest, Stage, default);
            Assert.Equal(Checkpoint(expectedWeight), input);
            expectedWeight = (expectedWeight + 2f) / 2f;
            expectedLoss /= 4f;
            Assert.Equal(Checkpoint(expectedWeight), current);
            Assert.Equal(expectedLoss, Evaluate(expectedWeight, 1, X).Loss);
            var replay = await run.CommitAsync(step, digest, Stage, default);
            Assert.Equal(current, replay);
            Assert.Equal(step, updates);
            Assert.Equal(step, run.CommittedSteps);
            Assert.NotNull(trace);
            if (directory != null)
                traces.Add(new { step, beforeSha256 = digest, measured = trace, weight = expectedWeight,
                    loss = expectedLoss, afterSha256 = Digest(current), bytes = current.Length,
                    writes = updates, replayVerified = true });
        }
        if (directory == null) return;
        Directory.CreateDirectory(directory);
        var report = new { schema = 1, precision = "FP32", phaseOwner = "CPU", rate = Rate,
            input = X, target = Target, epsilon = Epsilon, frozenBias = 1,
            forwardSha256 = Digest(Forward), backwardSha256 = Digest(Backward), networkBytes = 0,
            billedUsd = 0m, processIo = ProcessIo.Since(io), traces };
        File.WriteAllBytes(Path.Combine(directory, "trained.safetensors"), current);
        File.WriteAllBytes(Path.Combine(directory, "training.json"),
            JsonSerializer.SerializeToUtf8Bytes(report, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = true
            }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LossOfAnUnpublishedCandidateNeverAllowsAPartialResume(bool cancelled)
    {
        var run = new TrainingStepTransaction<byte[]>(2, Processor.Cpu, Owner);
        var original = Checkpoint(0);
        var committed = await run.CommitAsync(1, Digest(original), ct => Task.FromResult(Update(original, ct)), default);
        using var stop = new CancellationTokenSource();
        Task<byte[]> Next() => run.CommitAsync(2, Digest(committed), ct =>
        {
            byte[] candidate = Update(committed, ct);
            Assert.Equal(Checkpoint(1.5f), candidate);
            if (!cancelled) throw new IOException("The worker stopped before publishing the candidate.");
            stop.Cancel();
            return Task.FromResult(candidate);
        }, stop.Token);
        if (cancelled) await Assert.ThrowsAnyAsync<OperationCanceledException>(Next);
        else await Assert.ThrowsAsync<IOException>(Next);
        Assert.Equal(1, run.CommittedSteps);
        Assert.Equal(Checkpoint(1), await run.CommitAsync(1, Digest(original),
            _ => throw new InvalidOperationException("Unexpected repeat."), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.CommitAsync(2, Digest(committed),
            _ => Task.FromResult(Checkpoint(1.5f)), default));
    }
}
