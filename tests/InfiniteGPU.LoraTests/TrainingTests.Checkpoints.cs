using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using TorchSharp;

namespace InfiniteGPU.LoraTests;

internal static partial class TrainingTests
{
    internal static async Task VerifyActivationCheckpointsAsync(CancellationToken ct)
    {
        foreach (var (tied, projectFirst, stream, layers, parts) in new[]
        {
            (false, false, false, 8, 2),
            (true, true, true, 9, 3),
            (true, false, true, 7, 2),
            (false, false, false, 51, 1),
            (false, false, true, 52, 2)
        })
        {
            long baseline = torch.Tensor.TotalCount;
            await Compare(tied, projectFirst, stream, layers, parts);
            Require(torch.Tensor.TotalCount == baseline);
        }

        async Task Compare(bool tied, bool projectFirst, bool stream, int layers, int parts)
        {
            using var model = new ModelFixture(tied, layers: layers);
            var (reference, _, plain) = model.Open(parts, 3, projectFirst, stream: stream);
            string? schedule = layers switch
            {
                9 => "rkkkkkrrk", // Retain two, three and one layers respectively.
                52 => new string('r', 23) + "kkk" + new string('r', 19) + "kkkkkkk",
                _ => null
            };
            var (candidate, stages, probe) = model.Open(parts, 3, projectFirst, stream: stream,
                checkpoint: true, checkpointPattern: schedule);
            await using var a = reference;
            await using var b = candidate;
            var stage = stages[0].Definition;
            int[] groups = stages.Select(s => PipelinePlanner.CheckpointLayers(model.Config.Shape,
                stage.Workload, s.Definition.Layers)).ToArray();
            Require(groups[0] < stage.Layers.Count && (layers != 51 || groups[0] > 1));
            if (layers == 9) Require(groups.SequenceEqual([2, 3, 1]));
            if (layers == 52) Require(groups.SequenceEqual([3, 7]));
            if (layers == 9)
                foreach (var local in stages) local.DisableGradients = true;
            if (parts > 1)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stages[0].Before = (request, _) =>
                {
                    if (request is { Op: DecoderOp.Backward, Position: 1 }) stop.Cancel();
                    return Task.CompletedTask;
                };
                await RejectAsync<OperationCanceledException>(() => b.TrainBatchAsync(Inputs, Rate, 1, stop.Token));
                Require(b.Version == 0 && probe.Active == 0);
                stages[0].Before = null;
                probe.Clear();
            }
            double loss = 0, norm = 0, delta = 0;
            for (int step = 0; step < 3; step++)
            {
                var expected = await a.TrainBatchAsync(Inputs, Rate, .1, ct);
                var actual = await b.TrainBatchAsync(Inputs, Rate, .1, ct);
                Require(expected.Version == actual.Version && expected.Examples == Tokens && actual.Examples == Tokens);
                loss = Math.Max(loss, Math.Abs(expected.Loss - actual.Loss));
                norm = Math.Max(norm, Math.Abs(expected.GradientNorm - actual.GradientNorm));
                delta = Math.Max(delta, AdapterWeights.Compare(AdapterWeights.Read(await a.SnapshotAsync(ct)),
                    AdapterWeights.Read(await b.SnapshotAsync(ct)), 2e-6));
            }
            Require(loss < 1e-5 && norm < 1e-5);
            Require(probe.PackedSequences == plain.PackedSequences && probe.PackedSequences > 0 &&
                probe.Frames == plain.Frames && probe.MaxTokens == plain.MaxTokens);
            await b.RestoreAsync(await a.SnapshotAsync(ct), ct);
            var original = await PredictAsync(a, ct);
            var restored = await PredictAsync(b, ct);
            Require(original.Id == restored.Id && Math.Abs(original.Score - restored.Score) < 1e-5);
            Console.WriteLine($"PASS checkpoint {layers} layers, groups of {string.Join("/", groups)}, {parts} stages, " +
                $"stream={stream}, {probe.Frames} packed frames, Δloss {loss:E2}, Δnorm {norm:E2}, Δweights {delta:E2}.");
        }
    }
}
