using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Language.Transformer;

internal static partial class TensorParallelChecks
{
    private static async Task VerifyConditionalAsync(DecoderConfig model)
    {
        foreach (var (relative, speech, heads, paged, stream) in new[]
        {
            (false, false, 6, false, false), (false, false, 2, true, true),
            (false, true, 6, true, false), (false, true, 1, false, true),
            (true, false, 6, false, true), (true, false, 2, true, false)
        })
        {
            var rules = new GenerationSettings
            {
                DecoderStartTokenId = 7, NoRepeatNgramSize = 2, BadWordsIds = [[17], [9, 3]],
                BeginSuppressTokens = [4, 5], SuppressTokens = [8, 24],
                Languages = speech ? new() { ["<|fr|>"] = 31, ["<|en|>"] = 29 } : null,
                Tasks = speech ? new() { ["transcribe"] = 45 } : null, NoTimestampsTokenId = speech ? 53 : null
            };
            const string shared = "model.shared.weight";
            bool tied = !speech;
            var cross = new CrossAttentionGeometry("model.decoder.", shared, tied ? shared : "proj_out.weight",
                7, 3, 1, !relative && !speech, relative || speech, !relative && !speech, true,
                relative ? "" : new string((char)8191, 2), !relative && !speech, relative || speech ? 0 : 2)
            {
                VariableRows = !speech,
                Relative = relative ? new(16, 64, true, paged, paged, 4) : null
            }.WithPrefix(rules.SpeechPrefix(0, model.VocabSize, model.MaxPositionEmbeddings, null),
                rules.RequiredHistory(model.MaxPositionEmbeddings));
            var config = model with
            {
                ModelType = CrossAttentionGeometry.Implementation, NumHiddenLayers = 2,
                NumAttentionHeads = heads, NumKeyValueHeads = heads, HeadDim = relative ? 24 : null,
                AttentionBias = !relative, MlpBias = !relative, HiddenAct = relative ? "relu" : "gelu",
                TieWordEmbeddings = tied, CrossAttention = cross, Generation = rules
            };
            var codes = WeightLayout.Enumerate(config.Shape, new(0, 2), false).Select(_ => (byte)GgmlType.F32);
            config = config with { Storage = new(codes.ToArray(), false, false) };
            var workload = new Workload(16, 2, InferenceOnly: true, ReturnToEmbedding: tied)
            {
                LeaderMediaFileBytes = 33L + cross.SourceRows * model.HiddenSize * sizeof(float),
                StreamWeights = stream, AttentionPageTokens = paged ? 2 : 0
            };
            await VerifyModelAsync(config, workload);
        }
    }

    private sealed class SourceRows(int width, int length) : IDecoderSource
    {
        public float[] Read(DecoderRequest request, int rows, CancellationToken ct)
        {
            var values = new float[Math.Min(length - request.Position, rows) * width];
            for (int i = 0; i < values.Length; ++i) values[i] = MathF.Cos((i + request.Position * width) * .17f);
            return values;
        }

        public void Release(Guid session) { }
    }

    private static async Task CompareConditionalAsync(DecoderStage serial, DecoderPipeline baseline,
        List<WireRank> ranks, DecoderPipeline pipeline)
    {
        var (model, job, _) = serial.Definition;
        var source = model.CrossAttention!;
        int rows = source.VariableRows ? source.SourceRows - 2 : source.SourceRows;
        var prefix = model.Generation!.SpeechPrefix(0, model.VocabSize, model.MaxPositionEmbeddings, null)
            .Select(t => t ?? -1).ToArray();
        serial.AttachSource(new SourceRows(model.HiddenSize, rows));
        ranks[0].Stage.AttachSource(new SourceRows(model.HiddenSize, rows));
        const int outputs = 5;
        var expected = new Queue<PredictedToken>();
        await foreach (var token in baseline.GenerateConditionedAsync(prefix, outputs, sourceRows: rows)) expected.Enqueue(token);
        float error = 0;
        await foreach (var token in pipeline.GenerateConditionedAsync(prefix, outputs, sourceRows: rows))
        {
            var original = expected.Dequeue();
            if (token.Id != original.Id) throw new InvalidDataException("A conditional prediction changed.");
            error = Math.Max(error, Math.Abs(token.Score - original.Score));
        }
        if (expected.Count != 0 || !(error <= 5e-5f) || ranks.Any(r => r.Active != 0))
            throw new InvalidDataException($"Conditional generation changed or leaked a cache, error {error:G6}.");
        var group = new ClusterJob(Guid.NewGuid(), new HubRevision(RepositoryFixture.Repository,
            RepositoryFixture.Revision, false, model), job, ranks.Select(r => r.Definition.Layers).ToArray(),
            outputs, 0, 0, 0, 1 << 20)
        {
            SourceWindows = 1, WindowsByItem = source.VariableRows ? [1] : null,
            SourceRowsByWindow = source.VariableRows ? [rows] : null
        };
        group.ValidatePurpose();
        long physical = group.SourceCalls() + source.PrefixCalls(job.ChunkTokens, false) + outputs;
        var usage = new GenerationUsage(prefix.Length, [outputs], ["length"], [prefix.Length]);
        var calls = TensorCalls.Measure(group, usage, physical, outputs);
        foreach (var rank in ranks)
        {
            var slice = rank.Definition.Layers.Slice!;
            if (rank.Calls != calls.For(slice) || rank.SourceCalls != (slice.Heads == 0 ? 0 : group.SourceCalls()) ||
                slice.Index > 0 && rank.Calls > group.MaximumPeerCalls(rank.Definition.Layers))
                throw new InvalidDataException("Unexpected source transfer or conditional reduction count.");
        }
        string family = source.Relative != null ? "T5" : source.VariableRows ? "BART" : "Whisper";
        Console.WriteLine($"PASS {family} {model.NumAttentionHeads} heads, source={rows}, pages={job.AttentionPageTokens}, " +
            $"stream={job.StreamWeights}, max score error {error:G6}.");
    }
}
