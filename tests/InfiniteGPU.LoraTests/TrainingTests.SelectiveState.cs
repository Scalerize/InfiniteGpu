using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Node;

namespace InfiniteGPU.LoraTests;

internal static partial class TrainingTests
{
    private static async Task VerifySelectiveStatesAsync(CancellationToken ct)
    {
        foreach (bool tied in new[] { false, true })
        {
            var state = new SelectiveStateGeometry("backbone.", 7, 3, 4, Bias: !tied, ConvolutionBias: tied, FloatResidual: true);
            using var fixture = new ModelFixture(tied, state: state);
            var prompt = Enumerable.Range(1, 23).Select(i => i % 12 + 1).ToArray();
            var job = new Workload(64, 32, 1, 4, ReturnToEmbedding: tied);
            await using var whole = fixture.Open(1, job).Pipeline;
            var source = fixture.Open(3, job with
            {
                StreamWeights = true, CheckpointActivations = true, ConcurrentSequences = 2
            });
            await using var split = source.Pipeline;
            var inference = job with { StreamWeights = true, InferenceOnly = true, ChunkTokens = 3 };
            double maximum = 0;
            for (int step = 0; step < 3; step++)
            {
                var a = await whole.TrainBatchAsync(Inputs, .01, 1, ct);
                var b = await split.TrainBatchAsync(Inputs, .01, 1, ct);
                Require(a.GradientNorm > 0 && b.Examples == a.Examples);
                maximum = Math.Max(maximum, Math.Abs(a.Loss - b.Loss));
                maximum = Math.Max(maximum, Math.Abs(a.GradientNorm - b.GradientNorm));
                var snapshot = await split.SnapshotAsync(ct);
                var baseline = AdapterWeights.Read(await whole.SnapshotAsync(ct));
                var actual = AdapterWeights.Read(snapshot);
                Require(actual.Length == baseline.Length);
                for (int i = 0; i < actual.Length; i++)
                    maximum = Math.Max(maximum, Math.Abs(baseline[i] - actual[i]));

                // A raw snapshot is stage-local. The archive maps logical layers onto a new cut.
                var target = fixture.Open(2, inference, initialVersion: split.Version);
                await using var streamed = target.Pipeline;
                var directory = Directory.CreateTempSubdirectory("infinitegpu-selective-");
                try
                {
                    string path = Path.Combine(directory.FullName, "checkpoint");
                    string hash = (await WeightCatalog.BuildAsync(fixture, fixture.Config.Shape, ct)).BaseSha256();
                    await AdapterFiles.SaveAsync(path, fixture.Config, source.Stages[0].Definition.Workload,
                        source.Stages, split.Version, "fixture", hash, ct);
                    int restored = await AdapterFiles.RestoreAsync(path, fixture.Config, inference,
                        target.Stages, 8192, "fixture", hash, ct);
                    Require(restored == split.Version);
                }
                finally { directory.Delete(recursive: true); }

                var expected = new List<(int Token, double Score)>();
                await foreach (var token in whole.GenerateAsync(prompt, 4, ct)) expected.Add((token.Id, token.Score));
                int index = 0;
                await foreach (var token in streamed.GenerateAsync(prompt, 4, ct))
                {
                    Require(token.Id == expected[index].Token);
                    maximum = Math.Max(maximum, Math.Abs(token.Score - expected[index++].Score));
                }
                Require(index == 4);
            }
            Console.WriteLine($"Selective state, tied={tied}, 3 updates, 1/3 stages, 2-stage restored decode, error {maximum:E3}.");
            Require(maximum < 1e-4);
        }
    }
}
