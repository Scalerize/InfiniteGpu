using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.LoraTests;

internal static partial class TrainingTests
{
    internal static async Task VerifyTrainingProfilesAndArchiveAsync(CancellationToken ct)
    {
        await VerifyTrainingProfilesAsync(ct);
        await VerifyLocalAdapterAsync(ct);
        await VerifyRecoveryAsync(ct);
        await VerifyDrainAndRestoreAsync(ct);
        Console.WriteLine("PASS LoRA phase checks, interrupted commit and checkpoint recovery.");
    }

    private static async Task VerifyTrainingProfilesAsync(CancellationToken ct)
    {
        using var model = new ModelFixture(true);
        var digest = model.Fingerprint();
        var (pipeline, stages, _) = model.Open(2, 1, true);
        await using var release = pipeline;
        var saved = await pipeline.SnapshotAsync(ct);
        var full = stages[^1].TrainingProfile;
        int requests = 0;
        int phases = 0;
        foreach (var stage in stages)
            stage.Before = (request, _) =>
            {
                Interlocked.Increment(ref requests);
                Interlocked.Or(ref phases, (int)DecoderTrainingProfile.Phase(request.Op));
                return Task.CompletedTask;
            };

        Task Train() => pipeline.TrainStepAsync([1, 2, 3], Rate, 1, ct);
        foreach (var phase in Enum.GetValues<TrainingCapabilities>().Where(p => p != TrainingCapabilities.None))
        {
            Require(full.Allows(phase));
            stages[^1].TrainingProfile = new(Processor.Cpu, full.Phases & ~phase);
            await RejectAsync<NotSupportedException>(Train);
            if (phase == TrainingCapabilities.Checkpoint)
            {
                await RejectAsync<NotSupportedException>(() => pipeline.SnapshotAsync(ct));
                await RejectAsync<NotSupportedException>(() => pipeline.RestoreAsync(saved, ct));
            }
        }
        foreach (var processor in new[] { Processor.Gpu, Processor.Npu, Processor.Unverified })
        {
            stages[^1].TrainingProfile = new(processor, full.Phases);
            await RejectAsync<NotSupportedException>(Train);
        }
        stages[^1].TrainingProfile = new(Processor.Cpu, (TrainingCapabilities)255);
        await RejectAsync<NotSupportedException>(Train);
        stages[^1].TrainingProfile = default;
        await RejectAsync<NotSupportedException>(Train);
        Require(requests == 0 && pipeline.Version == 0);

        foreach (var op in Enum.GetValues<DecoderOp>())
        {
            var phase = DecoderTrainingProfile.Phase(op);
            if (phase != TrainingCapabilities.None) Require(TrainingPhasePolicy.Allows(Processor.Cpu, full.Phases, phase));
        }
        Require(DecoderTrainingProfile.Phase(DecoderOp.TensorReadGradient) == TrainingCapabilities.Reduction &&
            DecoderTrainingProfile.Phase(DecoderOp.TensorWriteGradient) == TrainingCapabilities.Reduction &&
            DecoderTrainingProfile.Phase(DecoderOp.TensorTrainAttention) == TrainingCapabilities.Forward &&
            DecoderTrainingProfile.Phase(DecoderOp.TensorBackwardStateStep) == TrainingCapabilities.Backward &&
            DecoderTrainingProfile.Phase(DecoderOp.Abort) == TrainingCapabilities.None);
        stages[^1].TrainingProfile = full;
        await Train();
        var trained = await pipeline.SnapshotAsync(ct);
        Require(trained.Version == 1 && phases == (int)full.Phases && model.Fingerprint() == digest);
        Require(!AdapterWeights.Read(saved).SequenceEqual(AdapterWeights.Read(trained)));
        var target = model.Open(2, 1, true, inferenceOnly: true);
        await using var inference = target.Pipeline;
        Require(target.Stages.All(s => s.TrainingProfile.Phases == TrainingCapabilities.None));
        await inference.RestoreAsync(trained, ct);
        await RejectAsync<ArgumentException>(() => inference.TrainStepAsync([1, 2, 3], Rate, 1, ct));
        Require(inference.Version == 1 && model.Fingerprint() == digest);
        Console.WriteLine("PASS LoRA CPU phase preflight before any call, five phases observed, inference-only adapter protected.");
    }
}
