using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using TorchSharp;

namespace InfiniteGPU.LoraTests;

internal static partial class TrainingTests
{
    private static async Task VerifyPagedEvaluationAsync(CancellationToken ct)
    {
        var scratch = Directory.CreateTempSubdirectory("InfiniteGpu-LoRA-");
        try
        {
            foreach (bool replay in new[] { false, true })
            {
                long baseline = torch.Tensor.TotalCount;
                await EvaluateBetweenUpdates(replay, scratch, ct);
                Require(torch.Tensor.TotalCount == baseline);
            }
        }
        finally { scratch.Delete(); }
    }

    private static async Task EvaluateBetweenUpdates(bool replay, DirectoryInfo scratch, CancellationToken ct)
    {
        using var model = new ModelFixture(tied: replay, layers: replay ? 9 : 8);
        var work = new Workload(64, 16, 3, 4, ReturnToEmbedding: replay)
        {
            StreamWeights = replay, CheckpointActivations = replay, AttentionPageTokens = replay ? 1 : 5,
            CheckpointPattern = replay ? "rkkkkkrrk" : null
        };
        int parts = replay ? 3 : 2;
        var (plain, _, plainProbe) = model.Open(parts, 3, replay, stream: replay);
        var (paged, stages, pagedProbe) = model.Open(parts, work, scratch.FullName);
        await using var a = plain;
        await using var b = paged;

        // A training pipeline can overlap packed frames but hosts only one evaluation.
        // Leave the first history open while attempting to start another.
        int[] prompt = Enumerable.Range(0, 37).Select(i => 1 + i % 27).ToArray();
        var first = new DecoderRequest(DecoderOp.Decode, Guid.NewGuid(), Tokens: prompt[..16]);
        await stages[0].RunAsync(first, ct);
        Require(scratch.EnumerateFiles().Count() == 1);
        await RejectAsync<InvalidOperationException>(() =>
            stages[0].RunAsync(first with { Session = Guid.NewGuid() }, ct).AsTask());
        await stages[0].RunAsync(new(DecoderOp.Release, first.Session), ct);
        Require(!scratch.EnumerateFiles().Any());

        // Cancel after a page is live and before the next prompt chunk. A following
        // gradient pass must see neither a private file nor any retained score tiles.
        long tensors = torch.Tensor.TotalCount;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stages[0].Before = (request, _) =>
        {
            if (request is { Op: DecoderOp.Decode, Position: 16 }) stop.Cancel();
            return Task.CompletedTask;
        };
        await RejectAsync<OperationCanceledException>(() => Generate(b, prompt, stop.Token));
        stages[0].Before = null;
        Require(!scratch.EnumerateFiles().Any() && torch.Tensor.TotalCount == tensors);

        double error = 0;
        for (int step = 0; step < 3; step++)
        {
            var reference = await a.TrainBatchAsync(Inputs, Rate, .1, ct);
            var actual = await b.TrainBatchAsync(Inputs, Rate, .1, ct);
            Require(actual.Examples == Tokens && reference.Examples == Tokens);
            Require(Math.Abs(reference.Loss - actual.Loss) < 1e-5 &&
                Math.Abs(reference.GradientNorm - actual.GradientNorm) < 1e-5);
            AdapterWeights.Compare(AdapterWeights.Read(await a.SnapshotAsync(ct)),
                AdapterWeights.Read(await b.SnapshotAsync(ct)), 2e-6);
            var expected = await Generate(a, prompt, ct);
            tensors = torch.Tensor.TotalCount;
            var result = await Generate(b, prompt, ct);
            Require(!scratch.EnumerateFiles().Any() && torch.Tensor.TotalCount == tensors);
            Require(result.Count == expected.Count && result.Count > 0);
            for (int i = 0; i < result.Count; ++i)
            {
                Require(result[i].Id == expected[i].Id);
                error = Math.Max(error, Math.Abs(result[i].Score - expected[i].Score));
            }
        }
        Require(error < 1e-5 && plainProbe.PackedSequences == pagedProbe.PackedSequences &&
            plainProbe.Frames == pagedProbe.Frames && plainProbe.MaxTokens == pagedProbe.MaxTokens);
        Console.WriteLine($"PASS paged evaluation at {work.AttentionPageTokens} rows, replay={replay}, " +
            $"{pagedProbe.PackedSequences} packed sequences, max score difference {error:E2}.");

        static async Task<List<PredictedToken>> Generate(DecoderPipeline pipeline, int[] prompt, CancellationToken ct)
        {
            var values = new List<PredictedToken>();
            await foreach (var token in pipeline.GenerateAsync(prompt, 3, ct)) values.Add(token);
            return values;
        }
    }
}
