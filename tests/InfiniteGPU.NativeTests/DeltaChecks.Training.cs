using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

internal static partial class DeltaChecks
{
    internal static async Task TrainingAsync(string directory, CancellationToken ct)
    {
        set_num_threads(1);
        long baseline = Tensor.TotalCount;
        var archive = new SafeTensorArchive(directory);
        var config = DecoderConfig.Read(directory, archive: archive);
        var raw = config.Shape.Delta ?? throw new InvalidDataException("A recurrent decoder is required.");
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Recurrent-");
        try
        {
            var reference = await Train(config, archive, false);
            Compare(reference, await Train(config, archive, true), "tiled safetensors");
            Compare(reference, await Train(config, archive, true, true), "checkpointed safetensors");
            string file = Path.Combine(temp.FullName, "recurrent.gguf");
            ConvertToGguf(file, config.Shape, raw, archive, raw.JointProjection, raw.GroupedProjections);
            var header = await GgufHeader.ReadAsync(file, 32 << 20, false, ct);
            var converted = new GgufArchive(file, header);
            Compare(reference, await Train(converted.Config, converted, true), "tiled GGUF");
            Compare(reference, await Train(converted.Config, converted, true, true), "checkpointed GGUF");
        }
        finally { temp.Delete(true); }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException($"Leaked {Tensor.TotalCount - baseline} tensors.");

        static void Compare((StepReport Report, byte[] Weights, PredictedToken Token) a,
            (StepReport Report, byte[] Weights, PredictedToken Token) b, string format)
        {
            double loss = Math.Abs(a.Report.Loss - b.Report.Loss);
            double grad = Math.Abs(a.Report.GradientNorm - b.Report.GradientNorm);
            double weights = AdapterLayoutChecks.Difference(a.Weights, b.Weights);
            double score = Math.Abs(a.Token.Score - b.Token.Score);
            if (!(a.Token.Id == b.Token.Id && loss < 1e-4 && grad < 1e-4 && weights < 1e-5 && score < 1e-4))
                throw new InvalidDataException($"{format} Δloss {loss:E3}, Δnorm {grad:E3}, Δadapter {weights:E3}, Δscore {score:E3}.");
            Console.WriteLine($"PASS recurrent {format}, 2 updates, Δloss {loss:E3}, Δnorm {grad:E3}, Δadapter {weights:E3}, Δscore {score:E3}.");
        }

        async Task<(StepReport Report, byte[] Weights, PredictedToken Token)> Train(
            DecoderConfig model, IWeights weights, bool streamed, bool checkpoint = false)
        {
            int context = Math.Min(32, model.MaxPositionEmbeddings);
            var work = new Workload(context, context, 2, AdapterRank: 4, SourceWeightBytes: model.SourceWeightBytes,
                ReturnToEmbedding: model.TieWordEmbeddings) { StreamWeights = streamed, CheckpointActivations = checkpoint };
            WorkerOffer[] offers = [new("a", 768L << 20, 10e9, 60e6, .001, false),
                new("b", 640L << 20, 12e9, 40e6, .002, false)];
            var plan = PipelinePlanner.Plan(model.Shape, work, offers, streamed && !checkpoint ? 2 : 1);
            if (checkpoint && model.NumHiddenLayers > 1 &&
                PipelinePlanner.CheckpointLayers(model.Shape, work, plan.Stages[0].Layers) == model.NumHiddenLayers)
                throw new InvalidDataException("This training probe did not exercise activation replay.");
            long assigned = 0;
            var stages = new List<IDecoderStage>();
            try
            {
                foreach (var stage in plan.Stages)
                {
                    var def = new StageDefinition(model, work, stage.Layers);
                    if (def.PeakBytes != stage.PeakBytes) throw new InvalidDataException("Inconsistent worker memory.");
                    long bytes = WeightLayout.ForStage(model.Shape, stage.Layers, work.ReturnToEmbedding)
                        .Sum(t => weights.Resolve(t.Name).Length);
                    if (bytes != PipelinePlanner.StoredBytes(model.Shape, work, stage.Layers))
                        throw new InvalidDataException("Inconsistent checkpoint range.");
                    assigned += bytes;
                    stages.Add(new DecoderStage(def, weights, def.PeakBytes, ct: ct));
                }
                if (assigned != PipelinePlanner.ModelBytes(model.Shape, model.SourceWeightBytes))
                    throw new InvalidDataException("Missing or repeated weights.");
                await using var pipeline = new DecoderPipeline(stages);
                stages.Clear();
                int[][] batch = [Enumerable.Range(1, Math.Min(context, 22)).ToArray(), [6, 8, 2, 5], [4, 3, 5, 6]];
                var first = await pipeline.TrainBatchAsync(batch, .01, 1, ct);
                var second = await pipeline.TrainBatchAsync(batch, .01, 1, ct);
                if (first.Version != 1 || second.Version != 2 || !(second.GradientNorm > 0) ||
                    second.Examples != batch.Sum(x => x.Length - 1))
                    throw new InvalidDataException("Invalid recurrent update.");
                var snapshot = await pipeline.SnapshotAsync(ct);
                var combined = AdapterArchive.Select(new(model, work, new(0, model.NumHiddenLayers)), snapshot.Stages);
                await foreach (var token in pipeline.GenerateAsync([1, 7, 2, 9], 1, ct)) return (second, combined, token);
                throw new InvalidDataException("No generation after training.");
            }
            finally
            {
                foreach (var stage in stages) await stage.DisposeAsync();
            }
        }
    }
}
