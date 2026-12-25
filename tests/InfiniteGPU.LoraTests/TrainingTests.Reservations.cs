using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;

namespace InfiniteGPU.LoraTests;

internal static partial class TrainingTests
{
    private static async Task VerifyTrainingOnlyAsync(CancellationToken ct)
    {
        using var model = new ModelFixture(tied: true);
        var work = new Workload(64, 16, 3, 4, ReturnToEmbedding: true)
            { TrainingOnly = true, CheckpointActivations = true, StreamWeights = true };
        var (limited, stages, probe) = model.Open(2, work);
        await using var a = limited;
        await using var b = model.Open(2, 3, true, stream: true).Pipeline;
        bool sent = false;
        stages[0].Before = (_, _) =>
        {
            sent = true;
            return Task.CompletedTask;
        };
        await RejectAsync<InvalidOperationException>(() => PredictAsync(a, ct));
        await RejectAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in a.GenerateBatchAsync([[1, 2, 3]], 1, ct))
                throw new InvalidDataException("A training-only batch produced a token.");
        });
        Require(!sent);
        stages[0].Before = null;
        var id = Guid.NewGuid();
        foreach (var operation in new[] { DecoderOp.Decode, DecoderOp.Project })
            await RejectAsync<InvalidOperationException>(() =>
                stages[0].RunAsync(new(operation, id, Tokens: [1, 2, 3]), ct).AsTask());

        var reference = await b.TrainBatchAsync(Inputs, Rate, .1, ct);
        var actual = await a.TrainBatchAsync(Inputs, Rate, .1, ct);
        Require(actual.Examples == Tokens && probe.PackedSequences == Inputs.Length &&
            Math.Abs(reference.Loss - actual.Loss) < 1e-5 &&
            Math.Abs(reference.GradientNorm - actual.GradientNorm) < 1e-5);
        var snapshot = await a.SnapshotAsync(ct);
        AdapterWeights.Compare(AdapterWeights.Read(await b.SnapshotAsync(ct)), AdapterWeights.Read(snapshot), 2e-6);
        var restored = model.Open(1, 1, true, inferenceOnly: true);
        await using var inference = restored.Pipeline;
        var merged = AdapterArchive.Select(restored.Stages[0].Definition, snapshot.Stages);
        await inference.RestoreAsync(new(snapshot.Version, [merged]), ct);
        var expected = await PredictAsync(b, ct);
        var resumed = await PredictAsync(inference, ct);
        Require(expected.Id == resumed.Id && Math.Abs(expected.Score - resumed.Score) < 1e-5);
        Console.WriteLine("PASS training-only reservation, decoder rejection, update and independent inference.");
    }
}
