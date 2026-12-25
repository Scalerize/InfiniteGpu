using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.HubTests;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.KernelTests;

internal static class LatentChecks
{
    internal static async Task RunAsync(CancellationToken ct)
    {
        var temp = Directory.CreateTempSubdirectory("latent-decoder-");
        try
        {
            // Independent PyTorch reference, with full causal score matrices,
            // separate K/V banks, and all four expert outputs mixed explicitly.
            await Check(false, 1, [new(4, 1.23309934f), new(12, 1.12632287f), new(18, 1.51299918f)]);
            await Check(true, 1, [new(20, .83559883f), new(8, 1.38380790f), new(18, .59690320f)]);
            await Check(false, 2, [new(12, 1.09268296f), new(18, 1.55173182f), new(8, .99006969f)]);
            await Check(true, 2, [new(20, .88979888f), new(8, 1.36345959f), new(6, .72335154f)]);
        }
        finally { temp.Delete(true); }

        async Task Check(bool packed, int groups, PredictedToken[] reference)
        {
            LatentFixture.Write(temp.FullName, packed);
            var weights = new SafeTensorArchive(temp.FullName);
            var config = DecoderConfig.Read(temp.FullName, archive: weights);
            config = config with { Experts = config.Experts! with { Groups = groups } };
            var job = new Workload(9, 7, ConcurrentSequences: 2);
            await Generate(job, [new(0, 5)]);
            await Generate(job with { ChunkTokens = 1 }, [new(0, 2), new(2, 3)]);
            await Generate(job with { ChunkTokens = 3, StreamWeights = true }, [new(0, 1), new(1, 3), new(4, 1)]);
            await Generate(job with { ChunkTokens = 4, AttentionPageTokens = 2, StreamWeights = true },
                [new(0, 1), new(1, 1), new(2, 1), new(3, 1), new(4, 1)]);
            if (groups == 1)
            {
                var reduced = job with { WeightBytes = 2, InferenceOnly = true };
                var bf16 = await Generate(reduced, [new(0, 5)], compare: false);
                var split = await Generate(reduced, [new(0, 2), new(2, 3)], compare: false);
                if (!bf16.SequenceEqual(split)) throw new InvalidDataException("BF16 changed at the stage boundary.");
            }

            async Task<PredictedToken[]> Generate(Workload workload, LayerRange[] parts, bool compare = true)
            {
                await using var pipeline = new DecoderPipeline(parts.Select(range => new IndexedDecoding.WireStage(
                    new DecoderStage(new(config, workload, range), weights, 512L << 20, ct: ct))));
                int[] prompt = [3, 12, 4, 1, 8, 7, 9];
                var actual = new List<PredictedToken>();
                await foreach (var item in pipeline.GenerateAsync(prompt, reference.Length, ct)) actual.Add(item);
                Console.WriteLine($"fp8={packed} groups={groups} stages={parts.Length} chunk={workload.ChunkTokens} {string.Join(' ', actual)}");
                if (actual.Count != reference.Length || actual.Any(t => !float.IsFinite(t.Score)))
                    throw new InvalidDataException("Incomplete or non-finite prediction.");
                for (int i = 0; compare && i < reference.Length; i++)
                    if (actual[i].Id != reference[i].Id || Math.Abs(actual[i].Score - reference[i].Score) > 3e-5)
                        throw new InvalidDataException($"Prediction {i} differs from {reference[i]}.");
                return actual.ToArray();
            }
        }
    }
}
